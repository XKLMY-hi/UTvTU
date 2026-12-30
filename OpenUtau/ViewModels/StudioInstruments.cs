using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.ViewModels;

// Present the same built-in instruments in the library and the editor. Never write
// them to the plug-in registry or include them in VST path checks and scan counts.
internal static class StudioInstruments {
    internal static string DisplayName(string? name, string? path, string uid) {
        if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        string? file = System.IO.Path.GetFileNameWithoutExtension(path?.Trim().TrimEnd('/', '\\'));
        return string.IsNullOrWhiteSpace(file) ? uid : file;
    }

    public static IEnumerable<VstPluginEntry> Builtins {
        get {
            foreach (var sound in BuiltinInstruments.Sounds) {
                string key = sound.Uid switch {
                    BuiltinInstruments.Piano => "piano",
                    BuiltinInstruments.Electric => "electric",
                    BuiltinInstruments.Bass => "bass",
                    BuiltinInstruments.Pad => "pad",
                    _ => "drums",
                };
                if (ThemeManager.TryGetString("instrument.builtin." + key, out var kind))
                    sound.Vendor += " · " + kind;
                yield return sound;
            }
        }
    }

    public static VstPluginEntry[] Choices(IEnumerable<VstPluginEntry> scanned, VstPluginEntry? current = null) {
        var choices = Builtins.Concat(scanned.Where(p => p.Type == VstPluginType.VST3 &&
                p.Role == VstPluginRole.Instrument && !BuiltinInstruments.Contains(p.Uid))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)).DistinctBy(p => p.Uid).ToList();
        if (current != null) {
            int i = choices.FindIndex(p => p.Uid == current.Uid);
            if (i < 0) choices.Add(current);
            else choices[i] = current;
        }
        return choices.ToArray();
    }
}
