using System.IO;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

internal sealed partial class UtvHistory {
    internal sealed record InfoEdit(ProjectInfo Before, ProjectInfo After, CoverChange? Cover) {
        internal void Verify(ref ProjectInfo info, ref string art, bool forward) {
            if (Before?.Name == null || After == null || string.IsNullOrWhiteSpace(After.Name) ||
                    After.Credits == null || info != (forward ? Before : After) ||
                    (Cover != null && (Cover.Before == null || Cover.After == null ||
                        art != (forward ? Cover.Before : Cover.After))))
                throw new InvalidDataException("Project details in UTV history do not match the project.");
            info = forward ? After : Before;
            if (Cover != null) art = forward ? Cover.After : Cover.Before;
            if (info.Credits == null && art.Length != 0)
                throw new InvalidDataException("Project artwork cannot exist without an album.");
        }
    }
}

public static partial class UtvProject {
    // This small, unprivileged home-page projection must commit or roll
    // back together with the full document. Older copies may have no table.
    static void WriteAlbumPreview(Database db, UProject project) {
        bool exists = db.Read("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='album_preview'") == "1";
        if (project.album is not { } album) {
            if (exists) db.Run("DELETE FROM album_preview");
            return;
        }
        string data = JsonSerializer.Serialize(new { project.name, album.template, album.coverJpeg });
        if (!exists) {
            db.Run("CREATE TABLE album_preview(data TEXT)");
        } else {
            if (db.Read("SELECT count(*) FROM album_preview") == "1" &&
                    db.Read("SELECT count(*) FROM album_preview WHERE data=?1", data) == "1") return;
            db.Run("DELETE FROM album_preview");
        }
        db.Run("INSERT INTO album_preview VALUES(?1)", data);
    }
}
