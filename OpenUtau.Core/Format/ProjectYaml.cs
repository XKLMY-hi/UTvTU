using System;
using System.IO;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;
using YamlDotNet.RepresentationModel;

namespace OpenUtau.Core.Format {
    /// <summary>Model codec shared by the desktop payload and compatibility readers.
    /// File identity, schema validation and migrations are owned by the caller.</summary>
    internal static class ProjectYaml {
        internal static (UProject Project, YamlMappingNode? Tree) Decode(string text, string filePath) {
            UProject project;
            YamlMappingNode? tree = null;
            try {
                project = Yaml.DefaultDeserializer.Deserialize<UProject>(text)
                    ?? throw new FileFormatException("Empty project file.");
            } catch (Exception ex) {
                throw new MessageCustomizableException(
                    $"Failed to parse project file: {filePath}",
                    $"<translate:errors.failed.openproject>:\n{filePath}",
                    new FileFormatException("Failed to parse project file.", ex));
            }

            // Keep extension data with its owner even when a singer or plug-in is unavailable.
            try {
                tree = UstxYaml.ParseTree(text);
                UstxYaml.CaptureAll(tree, project, message => Log.Warning($"Unknown key passthrough skipped: {message}"));
            } catch (Exception ex) {
                Log.Warning(ex, "Failed to capture unknown keys; the file will still load.");
            }
            return (project, tree);
        }

        internal static string Encode(UProject project) {
            string text = Yaml.DefaultSerializer.Serialize(project);
            if (!UstxYaml.HasAnyUnknown(project)) return text;
            var tree = UstxYaml.ParseTree(text);
            UstxYaml.MergeAll(tree, project);
            return UstxYaml.SerializeTree(tree);
        }
    }
}
