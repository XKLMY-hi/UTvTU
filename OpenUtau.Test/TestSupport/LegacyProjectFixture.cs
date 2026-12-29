using System.IO;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Test.TestSupport;

// Tests of legacy fixtures exercise the same read-only path as File → Migrate.
internal static class LegacyProjectFixture {
    internal static UProject Read(string path) =>
        UstxCompatibility.ReadForMigration(File.ReadAllText(path), path, out _);
}
