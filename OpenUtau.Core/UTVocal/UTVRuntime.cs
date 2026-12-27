using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.UTVocal;

public enum UTVRuntimeSource { Bundled, Environment, User, Config, Missing }

/// <summary>Only trusted local settings can select executables. Project and voice files never supply paths.</summary>
internal sealed record UTVRuntimeFiles(string Root, bool Bundled, string Device, UTVRuntimeSource Source) {
    public string Python => Bundled ? Path.Combine(Root, "engine", "python.exe")
        : Path.Combine(Root, ".venv", "Scripts", "python.exe");

    public string Script(string name) => Bundled ? Path.Combine(Root, name + ".py")
        : Path.Combine(Root, "private", "gen2", "editor", "utvtu21", name + ".py");

    public static UTVRuntimeFiles Resolve(string application, string? home, string? device,
            Func<string?>? readUserHome = null) {
        var bundle = Path.Combine(application, "UTVocal21");
        if (File.Exists(Path.Combine(bundle, "engine", "python.exe")))
            return new UTVRuntimeFiles(bundle, true, "cpu", UTVRuntimeSource.Bundled);
        var source = UTVRuntimeSource.Environment;
        if (string.IsNullOrWhiteSpace(home)) {
            source = UTVRuntimeSource.User;
            home = readUserHome?.Invoke();
        }
        if (string.IsNullOrWhiteSpace(home)) {
            source = UTVRuntimeSource.Config;
            var config = Path.Combine(application, "utvocal.home");
            if (File.Exists(config)) home = File.ReadAllText(config).Trim();
        }
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home.Trim()))
            throw new InvalidOperationException("UTVocal 2.1: select a local runtime or set UTVOCAL_HOME to an absolute path.");
        return FromHome(Path.GetFullPath(home.Trim()), device, source);
    }

    internal static UTVRuntimeFiles FromHome(string home, string? device, UTVRuntimeSource source) {
        bool portable = File.Exists(Path.Combine(home, "engine", "python.exe"));
        return new UTVRuntimeFiles(home, portable,
            portable ? "cpu" : string.IsNullOrWhiteSpace(device) ? "auto" : device.Trim().ToLowerInvariant(), source);
    }

    public UTVEngineStatus Inspect() {
        string? Missing(string path) => File.Exists(path) ? null : $"Missing UTVocal component: {path}";
        string? python = Missing(Python);
        return new UTVEngineStatus(Source == UTVRuntimeSource.Bundled, Device,
            python ?? Missing(Script("worker")) ?? (Device is "auto" or "cpu" or "cuda"
                ? null : "UTVOCAL_DEVICE must be auto, cpu or cuda."),
            python ?? Missing(Script("convert")));
    }
}

public static class UTVRuntime {
    static readonly UTVRuntimeSettings settings = new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    public static string? GetUserHome(string version) => settings.Read(version);
    public static void SetUserHome(string version, string? directory) => settings.Save(version, directory);
    public static UTVRuntimeSource Source(string version) {
        if (version != "2.1") return UTVRuntimeSource.Missing;
        try { return Files.Source; }
        catch (Exception e) when (IsConfigurationError(e)) { return UTVRuntimeSource.Missing; }
    }

    internal static UTVRuntimeFiles Files => UTVRuntimeFiles.Resolve(AppContext.BaseDirectory,
        Environment.GetEnvironmentVariable("UTVOCAL_HOME"), Environment.GetEnvironmentVariable("UTVOCAL_DEVICE"),
        () => GetUserHome("2.1"));
    public static string Root => Files.Root;
    public static string Python => Files.Python;
    public static string Script(string name) => Files.Script(name);

    static bool IsConfigurationError(Exception e) => e is InvalidOperationException or ArgumentException or IOException
        or UnauthorizedAccessException or NotSupportedException;
    internal static UTVEngineStatus Inspect() {
        try { return Files.Inspect(); }
        catch (Exception e) when (IsConfigurationError(e)) {
            return new UTVEngineStatus(false, "", e.Message, e.Message);
        }
    }

    static readonly SemaphoreSlim gate = new(1, 1);
    static SingerProcess? process;
    static UTVRuntimeFiles? activeFiles;
    static UTVRuntime() {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => process?.Abort();
    }

    static SingerProcess Start(UTVRuntimeFiles files, CancellationToken token) {
        if (files.Inspect().RenderProblem is string problem) throw new InvalidOperationException(problem);
        string worker = files.Script("worker");
        if (files.Device != "auto") return new SingerProcess(files.Python, worker, files.Device, token);
        try { return new SingerProcess(files.Python, worker, "cuda", token); }
        catch (Exception ex) when (!token.IsCancellationRequested) {
            Serilog.Log.Warning(ex, "UTVocal CUDA unavailable, retrying CPU");
            return new SingerProcess(files.Python, worker, "cpu", token);
        }
    }

    // Always called while holding the same gate as synthesis. Opening a blank piano
    // roll can start exactly one worker before the first phrase exists. A second singer
    // reuses the model, and a settings change cannot interrupt a phrase in flight.
    static SingerProcess EnsureReady(CancellationToken token) {
        token.ThrowIfCancellationRequested();
        var files = Files;
        if (files != activeFiles || process is { IsAlive: false }) {
            var previous = process;
            process = null;
            previous?.Dispose();
            activeFiles = files;
            token.ThrowIfCancellationRequested();
        }
        return process ??= Start(files, token);
    }

    internal static async Task PrepareAsync(CancellationToken token) {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try {
            await Task.Run(() => EnsureReady(token), token).ConfigureAwait(false);
        } finally {
            gate.Release();
        }
    }

    internal static T Run<T>(RenderPhrase phrase, CancellationToken token,
            Func<Bridge, string[], T> work, bool bindVoices = true) {
        token.ThrowIfCancellationRequested();
        var bank = (UTVSinger)phrase.singer;
        var grid = new HostGrid(phrase);
        gate.Wait(token);
        try {
            token.ThrowIfCancellationRequested();
            var worker = EnsureReady(token);
            try {
                using var cancel = token.Register(worker.Abort);
                string[] voices = bindVoices ? Array.ConvertAll(bank.Voices, voice => worker.Bind(voice)) : [];
                var result = work(new Bridge(worker, phrase, grid), voices);
                cancel.Dispose();
                token.ThrowIfCancellationRequested();
                return result;
            } catch {
                process = null;
                worker.Dispose();
                token.ThrowIfCancellationRequested();
                throw;
            }
        } finally {
            gate.Release();
        }
    }
}
