using System;
using System.Collections.Generic;
using System.IO;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace OpenUtau.Core.Format {
    /// <summary>Model codec shared by the desktop payload and compatibility readers.
    /// File identity, schema validation and migrations are owned by the caller.</summary>
    internal static class ProjectYaml {
        // Native files normally contain only modeled properties. Observe unmatched fields
        // in the actual deserializer, including quoted keys, nested objects and YAML aliases.
        // Never infer the absence of extensions from a header supplied by the file.
        sealed class DesktopReader {
            readonly IDeserializer reader;
            bool unmatched;

            internal DesktopReader() {
                reader = Yaml.CreateDeserializer()
                    .WithDuplicateKeyChecking()
                    .WithTypeInspector(inner => new ExtensionInspector(inner, this), where => where.OnTop())
                    .Build();
            }

            internal UProject? Read(string text, out bool hasExtensions) {
                lock (reader) {
                    unmatched = false;
                    var result = reader.Deserialize<UProject>(text);
                    hasExtensions = unmatched;
                    return result;
                }
            }

            sealed class ExtensionInspector(ITypeInspector inner, DesktopReader owner) : ITypeInspector {
                public IEnumerable<IPropertyDescriptor> GetProperties(Type type, object? container) =>
                    inner.GetProperties(type, container);

                public IPropertyDescriptor GetProperty(Type type, object? container, string name, bool ignoreUnmatched) {
                    var member = inner.GetProperty(type, container, name, ignoreUnmatched);
                    if (member == null) owner.unmatched = true;
                    return member!;
                }
            }
        }

        static readonly DesktopReader desktop = new();

        internal static (UProject Project, YamlMappingNode? Tree) Decode(string text, string filePath) =>
            ReadModel(text, filePath, native: false, requireTree: true);

        internal static (UProject Project, YamlMappingNode? Tree) DecodeDesktop(
                string text, string filePath, bool requireTree) =>
            ReadModel(text, filePath, native: true, requireTree);

        static (UProject Project, YamlMappingNode? Tree) ReadModel(
                string text, string filePath, bool native, bool requireTree) {
            UProject project;
            bool hasExtensions = false;
            try {
                project = (native ? desktop.Read(text, out hasExtensions) : Yaml.DefaultDeserializer.Deserialize<UProject>(text))
                    ?? throw new FileFormatException("Empty project file.");
            } catch (Exception ex) {
                throw new MessageCustomizableException(
                    $"Failed to parse project file: {filePath}",
                    $"<translate:errors.failed.openproject>:\n{filePath}",
                    new FileFormatException("Failed to parse project file.", ex));
            }

            if (!requireTree && !hasExtensions) return (project, null);
            YamlMappingNode? tree = null;
            // Keep extension data with its owner even when a singer or plug-in is unavailable.
            try {
                tree = UstxYaml.ParseTree(text);
                UstxYaml.CaptureAll(tree, project, message => Log.Warning($"Unknown key passthrough skipped: {message}"));
            } catch (Exception ex) {
                if (native) throw new InvalidDataException("Invalid UTV desktop extension data.", ex);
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
