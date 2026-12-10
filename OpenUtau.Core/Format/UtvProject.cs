using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    /// <summary>Explicit desktop copy of a singing arrangement in the experimental schema-3 directory.</summary>
    public static class UtvProject {
        const int Magic = 0x55545631;
        const string LegacyExtensionKey = "utvtu_desktop_v1";
        const string ExtensionKey = "utvtu_desktop_v2";
        static string Id() => Guid.NewGuid().ToString();
        static string Digest(JsonObject body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));

        public static string CreateCopy(string directory, UProject project) {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Experimental UTV requires Windows SQLite.");
            directory = Path.GetFullPath(directory);
            if (Directory.Exists(directory) || File.Exists(directory)) throw new IOException("Choose a new project directory.");
            if (project.parts.Any(p => p is not UVoicePart))
                throw new NotSupportedException("UTV desktop copies currently support singing parts only. Save audio projects as USTXP.");
            var session = UtvHistory.For(project);
            var history = session == null
                ? (session = new UtvHistory()).Capture(project, Array.Empty<UCommandGroup>(), 0)
                : DocManager.Inst.CaptureUtvHistory(project, session);
            string root = Id();
            var tracks = new Dictionary<string, object>();
            var clips = new Dictionary<string, object>();
            var sources = new Dictionary<string, object>();
            var channels = new Dictionary<string, object> { [root] = new { role = "master" } };
            var routes = new Dictionary<string, object>();
            var order = project.tracks.Select(_ => Id()).ToArray();
            for (int i = 0; i < order.Length; i++) {
                var t = project.tracks[i];
                string channel = Id();
                tracks.Add(order[i], new { name = t.TrackName, channel });
                channels.Add(channel, new { role = "track" });
                routes.Add(Id(), new { source = channel, target = root, role = "output" });
            }
            foreach (var part in project.parts.Cast<UVoicePart>()) {
                string source = session?.PartId(part).ToString() ?? Id();
                clips.Add(Id(), new { source, track = order[part.trackNo], anchor = "beat", tick = part.position });
                sources.Add(source, new { kind = "singing", events = Array.Empty<object>(), notes = part.notes.Select(n =>
                    new { id = session?.NoteId(n).ToString() ?? Id(), tick = n.position, length = n.duration, pitch = n.tone, lyric = n.lyric }).ToArray() });
            }
            var body = JsonSerializer.SerializeToNode(new { schema = 3, id = Id(), ppq = project.resolution,
                tempos = project.tempos.Select(t => new double[] { t.position, t.bpm }),
                meters = project.timeSignatures.Select(m => new[] { project.timeAxis.BarBeatToTickPos(m.barPosition, 0), m.beatPerBar, m.beatUnit }),
                tracks, clips, sources, order, resources = new JsonObject(), automation = new JsonObject(),
                mixer = new { master = root, channels, routes, devices = new JsonObject() } })!.AsObject();
            var oldBase = project.ustxVersion;
            var oldPlus = project.ustxpVersion;
            string yaml;
            try {
                project.ustxVersion = Ustx.kUstxVersion;
                project.ustxpVersion = Ustxp.kUstxpVersion;
                project.BeforeSave();
                yaml = Ustxp.SerializeForSave(project);
            } finally {
                project.ustxVersion = oldBase;
                project.ustxpVersion = oldPlus;
                project.AfterSave();
            }
            body[ExtensionKey] = new JsonObject { ["projection"] = Digest(body), ["yaml"] = yaml, ["history"] = JsonSerializer.SerializeToNode(history) };
            var stage = Path.Combine(Path.GetDirectoryName(directory)!, ".utv-" + Id());
            Directory.CreateDirectory(stage);
            try {
                Directory.CreateDirectory(Path.Combine(stage, "media"));
                using (var db = new Database(Path.Combine(stage, "project.utv"), 6)) {
                    string revision = Id();
                    db.Run($"PRAGMA application_id={Magic};");
                    db.Run("PRAGMA user_version=3");
                    db.Run("BEGIN IMMEDIATE");
                    db.Run("CREATE TABLE revision(id TEXT PRIMARY KEY,label TEXT,ops TEXT,body TEXT)");
                    db.Run("CREATE TABLE timeline(pos INTEGER PRIMARY KEY,id TEXT UNIQUE)");
                    db.Run("CREATE TABLE head(cursor INTEGER,saved TEXT)");
                    db.Run("INSERT INTO revision VALUES(?1,'Desktop copy','[]',?2)", revision, body.ToJsonString());
                    db.Run("INSERT INTO timeline VALUES(0,?1)", revision);
                    db.Run("INSERT INTO head VALUES(0,?1)", revision);
                    db.Run("COMMIT");
                }
                Directory.Move(stage, directory);
            } finally {
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
            }
            return Path.Combine(directory, "project.utv");
        }

        public static UProject OpenCopy(string file) {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Experimental UTV requires Windows SQLite.");
            using var db = new Database(file, 1);
            db.Run("PRAGMA trusted_schema=OFF");
            if (db.Read("PRAGMA application_id") != Magic.ToString() || db.Read("PRAGMA user_version") != "3")
                throw new InvalidDataException("Unsupported UTV format or version.");
            if (db.Read("SELECT count(*) FROM timeline") != "1" || db.Read("SELECT cursor FROM head") != "0")
                throw new NotSupportedException("This project contains framework revisions. Open it in the UTV framework.");
            var body = JsonNode.Parse(db.Read("SELECT body FROM head JOIN timeline ON pos=cursor JOIN revision ON revision.id=timeline.id"))!.AsObject();
            var key = body.ContainsKey(ExtensionKey) ? ExtensionKey : LegacyExtensionKey;
            var ext = body[key]?.AsObject() ?? throw new NotSupportedException("This UTV has no desktop fidelity data. Open it in the UTV framework.");
            body.Remove(key);
            if ((string?)ext["projection"] != Digest(body))
                throw new NotSupportedException("The arrangement was changed by another editor. Its desktop snapshot is no longer current.");
            var p = Ustxp.DeserializeDesktopCopy((string?)ext["yaml"] ?? throw new InvalidDataException("Missing desktop data."));
            var history = key == LegacyExtensionKey ? null : ext["history"]?.Deserialize<UtvHistory.Document>()
                ?? throw new InvalidDataException("Missing UTV history.");
            if (history != null) UtvHistory.ValidateProjection(history, body);
            UtvHistory.Attach(p, history);
            p.FilePath = string.Empty;
            p.Saved = false;
            return p;
        }

        // Windows supplies this SQLite ABI. Bind text parameters and never interpolate project data into SQL.
        sealed class Database : IDisposable {
            const string Lib = "winsqlite3.dll";
            IntPtr handle;
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] file,out IntPtr db,int flags,IntPtr vfs);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int size,out IntPtr stmt,IntPtr tail);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_bind_text(IntPtr stmt,int index,byte[] value,int size,IntPtr destructor);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr stmt);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text(IntPtr stmt,int col);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_errmsg(IntPtr db);
            static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s+"\0");
            public Database(string file,int flags) {
                int rc=sqlite3_open_v2(Utf8(file),out handle,flags,IntPtr.Zero);
                if(rc!=0){Dispose();throw new IOException("Cannot open UTV database ("+rc+").");}
            }
            public void Dispose(){if(handle!=IntPtr.Zero){sqlite3_close(handle);handle=IntPtr.Zero;}}
            void Check(int rc){if(rc!=0)throw new InvalidDataException(Marshal.PtrToStringUTF8(sqlite3_errmsg(handle)));}
            string Execute(string sql,bool read,string[] args){
                Check(sqlite3_prepare_v2(handle,Utf8(sql),-1,out var stmt,IntPtr.Zero));
                try {
                    for(int i=0;i<args.Length;i++){
                        var bytes=Utf8(args[i]);
                        Check(sqlite3_bind_text(stmt,i+1,bytes,bytes.Length-1,new IntPtr(-1)));
                    }
                    int rc=sqlite3_step(stmt);
                    string result="";
                    if(read && rc==100){result=Marshal.PtrToStringUTF8(sqlite3_column_text(stmt,0))??"";rc=sqlite3_step(stmt);}
                    if(rc!=101)Check(rc);
                    return result;
                } finally {sqlite3_finalize(stmt);}
            }
            public void Run(string sql,params string[] args)=>Execute(sql,false,args);
            public string Read(string sql)=>Execute(sql,true,Array.Empty<string>());
        }
    }
}
