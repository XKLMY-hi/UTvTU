"""Run without -O: tests create only a new temporary project."""
import json, os, sqlite3, subprocess, sys, tempfile, unittest
from pathlib import Path
from zipfile import ZipFile
import framework as f
import storage as st

FIX=Path(__file__).parent/"fixtures"

class Slice(unittest.TestCase):
    def setUp(self):
        tmp=tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root=Path(tmp.name)
        self.report=[]

    def test_midi(self):
        path=FIX/"phrase.mid"
        p=f.import_file(path,self.report)
        self.assertEqual(bytes.fromhex(p["original_midi_hex"]),path.read_bytes())
        s=next(iter(p["sources"].values()))
        raw=[(e["tick"],e["message"]["type"]) for e in s["events"]]
        self.assertEqual(raw[:5],[(0,"set_tempo"),(0,"note_on"),(0,"control_change"),(10,"note_on"),(20,"note_off")])
        self.assertEqual(p["tempos"],[(0,120)])
        self.assertEqual([(n["tick"],n["length"],n["channel"]) for n in s["notes"]],[(0,20,2),(10,30,2)])
        self.assertEqual([e["message"]["type"] for e in s["events"]][-3:],["program_change","pitchwheel","end_of_track"])
        track=f.to_singing(p,p["order"][0],"la",self.report,2)
        self.assertEqual(s["kind"],"midi")
        self.assertTrue(self.report)
        with self.assertRaisesRegex(ValueError,"monophonic"):
            f.export_voice(p,track,"ust",self.report)

    def test_formats(self):
        for name in ("melody.ust","melody.ustx"):
            p=f.import_file(FIX/name,self.report)
            for fmt in ("ust","ustx"):
                path=self.root/("out."+fmt)
                path.write_bytes(f.export_voice(p,p["order"][0],fmt,self.report))
                q=f.import_file(path,self.report)
                notes=next(iter(q["sources"].values()))["notes"]
                self.assertEqual([(n["tick"],n["length"],n["pitch"],n["lyric"]) for n in notes],[(120,240,62,"あ")])
                self.assertNotIn(b"ustxp_version",path.read_bytes())
        self.assertTrue(any(x["code"]=="unmapped" for x in self.report))
        self.assertTrue(any(x["code"]=="projection" for x in self.report))
        print(json.dumps(self.report,ensure_ascii=True))

    def test_project(self):
        folder=self.root/"work"
        p=f.import_file(FIX/"melody.ustx",self.report)
        song=next(iter(p["clips"]))
        track=f.add_track(p,"Audio")
        audio=f.place(p,track,"audio",[])
        p["clips"][audio].update(anchor="absolute",ns=500000000,trim_frames=17)
        del p["clips"][audio]["tick"]
        channel=p["tracks"][track]["channel"]
        p["mixer"]["routes"][f.uid()]=dict(source=channel,target=p["mixer"]["master"],role="send",gain=.4)
        device=f.uid()
        p["mixer"]["devices"][device]=dict(v=1,channel=channel,plugin="example.missing",opaque="AQID",missing=True)
        p["automation"][f.uid()]=dict(target=device,parameter="gain",points=[[0,.5]])
        db=st.create(folder,p)
        h=st.embed(folder,b"synthetic media fixture")
        def assets(q):
            q["resources"]["embedded"]=h
            q["resources"]["offline"]=dict(mode="external",uri="media/missing.wav")
            q["sources"][q["clips"][audio]["source"]]["resource"]="embedded"
        st.edit(db,"Assets",assets)
        before=st.current(db)
        def drag(q):
            q["clips"][song]["tick"]+=240
            q["clips"][audio]["ns"]+=250000000
        st.edit(db,"Together",drag)
        st.save(db)
        db.close()
        db=st.connect(folder)
        after=st.current(db)
        self.assertEqual(after["clips"][audio]["ns"],750000000)
        self.assertTrue(st.move(db,-1))
        self.assertEqual(st.current(db),before)
        db.close()
        db=st.connect(folder)
        self.assertTrue(st.move(db,1))
        self.assertEqual(st.current(db),after)
        st.edit(db,"Reorder",lambda q:q["order"].reverse())
        self.assertEqual(st.current(db)["mixer"],after["mixer"])
        def remove(q):
            q["order"].remove(track)
            q["tracks"][track]["offline"]=True
        st.edit(db,"Remove to offline placeholder",remove)
        self.assertEqual(st.current(db)["automation"],after["automation"])
        self.assertTrue(st.move(db,-1))
        self.assertNotIn("offline",st.current(db)["tracks"][track])
        self.assertTrue(st.move(db,-1))
        st.edit(db,"New branch",lambda q:q.update(title="alternate"))
        self.assertFalse(st.move(db,1))
        db.execute("pragma journal_mode=wal")
        prior=st.current(db)
        rc=subprocess.run([sys.executable,"-B",__file__,"interrupt",str(folder)]).returncode
        self.assertEqual(rc,73)
        self.assertEqual(st.current(db),prior)
        archive=self.root/"portable.zip"
        st.pack(folder,archive)
        db.close()
        dest=self.root/"relocated"
        st.unpack(archive,dest)
        restored=st.connect(dest)
        self.assertEqual(st.current(restored),prior)
        restored.close()
        self.assertEqual((dest/"media"/h["sha256"]).read_bytes(),b"synthetic media fixture")
        for case in ("badpath","corrupt"):
            invalid=self.root/(case+".zip")
            with ZipFile(archive) as z,ZipFile(invalid,"x") as out:
                for n in z.namelist():
                    out.writestr(n,b"wrong" if case=="corrupt" and n.startswith("media/") else z.read(n))
                if case=="badpath": out.writestr("../outside","x")
            with self.assertRaises(ValueError): st.unpack(invalid,self.root/"rejected")
            self.assertFalse((self.root/"rejected").exists())

if __name__=="__main__":
    if len(sys.argv)==3 and sys.argv[1]=="interrupt":
        db=st.connect(Path(sys.argv[2]))
        db.execute("begin immediate")
        db.execute("update head set cursor=0")
        os._exit(73)
    unittest.main(verbosity=2)
