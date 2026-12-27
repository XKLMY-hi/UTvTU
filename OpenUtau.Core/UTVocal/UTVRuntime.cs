using System;
using System.IO;
using System.Threading;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.UTVocal;

/// <summary>Executable paths come from the installed application or local developer configuration only.</summary>
internal sealed record UTVRuntimeFiles(string Root, bool Bundled, string Device) {
    public string Python => Bundled ? Path.Combine(Root, "engine", "python.exe")
        : Path.Combine(Root, ".venv", "Scripts", "python.exe");

    public string Script(string name) => Bundled ? Path.Combine(Root, name + ".py")
        : Path.Combine(Root, "private", "gen2", "editor", "utvtu21", name + ".py");

    public static UTVRuntimeFiles Resolve(string application, string? home, string? device) {
        var bundle = Path.Combine(application, "UTVocal21");
        if (File.Exists(Path.Combine(bundle, "engine", "python.exe")))
            return new UTVRuntimeFiles(bundle, true, "cpu");
        var config = Path.Combine(application, "utvocal.home");
        if (string.IsNullOrWhiteSpace(home) && File.Exists(config)) home = File.ReadAllText(config).Trim();
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home.Trim()))
            throw new InvalidOperationException("UTVocal 2.1: set UTVOCAL_HOME or install utvocal.home with an absolute path.");
        return new UTVRuntimeFiles(Path.GetFullPath(home.Trim()), false,
            string.IsNullOrWhiteSpace(device) ? "auto" : device.Trim().ToLowerInvariant());
    }

    public UTVEngineStatus Inspect() {
        string? Missing(string path) => File.Exists(path) ? null : $"Missing UTVocal component: {path}";
        string? python = Missing(Python);
        return new UTVEngineStatus(Bundled, Device,
            python ?? Missing(Script("worker")) ?? (Device is "auto" or "cpu" or "cuda"
                ? null : "UTVOCAL_DEVICE must be auto, cpu or cuda."),
            python ?? Missing(Script("convert")));
    }
}

public static class UTVRuntime {
    internal static UTVRuntimeFiles Files => UTVRuntimeFiles.Resolve(AppContext.BaseDirectory,
        Environment.GetEnvironmentVariable("UTVOCAL_HOME"), Environment.GetEnvironmentVariable("UTVOCAL_DEVICE"));
    public static string Root => Files.Root;
    public static string Python => Files.Python;
    public static string Script(string name) => Files.Script(name);

    internal static UTVEngineStatus Inspect() {
        try { return Files.Inspect(); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException
                or UnauthorizedAccessException or NotSupportedException) {
            return new UTVEngineStatus(false, "", e.Message, e.Message);
        }
    }

    static readonly SemaphoreSlim gate = new(1, 1);
    static SingerProcess? process;
    static UTVRuntime() {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => process?.Abort();
    }

    static SingerProcess Start(CancellationToken token) {
        var files = Files;
        if (files.Inspect().RenderProblem is string problem) throw new InvalidOperationException(problem);
        string worker = files.Script("worker");
        if (files.Device != "auto") return new SingerProcess(files.Python, worker, files.Device, token);
        try { return new SingerProcess(files.Python, worker, "cuda", token); }
        catch (Exception ex) when (!token.IsCancellationRequested) {
            Serilog.Log.Warning(ex, "UTVocal CUDA unavailable, retrying CPU");
            return new SingerProcess(files.Python, worker, "cpu", token);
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
            var worker = process ??= Start(token);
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
