"""Schema 3 snapshot history and portable project directories."""
import hashlib
import json
import os
import re
import sqlite3
import tempfile
from pathlib import Path
from uuid import uuid4
from zipfile import ZipFile, ZIP_DEFLATED

NAME="project.utv"
MAGIC=0x55545631

def digest(blob):
    return hashlib.sha256(blob).hexdigest()

def connect(folder):
    path=(folder/NAME).resolve()
    db=sqlite3.connect(path.as_uri()+"?mode=rw",uri=True)
    if db.execute("pragma application_id").fetchone()!=(MAGIC,) or db.execute("pragma user_version").fetchone()!=(3,):
        db.close()
        raise ValueError("Unsupported document")
    db.execute("pragma trusted_schema=OFF")
    return db

def create(folder,p):
    folder.mkdir()
    (folder/"media").mkdir()
    db=sqlite3.connect(folder/NAME)
    db.executescript(f"""pragma application_id={MAGIC}; pragma user_version=3;
        create table revision(id text primary key,label text,ops text,body text);
        create table timeline(pos integer primary key,id text unique);
        create table head(cursor integer,saved text);""")
    rid=str(uuid4())
    with db:
        db.execute("insert into revision values(?,?,?,?)",(rid,"Initial","[]",json.dumps(p)))
        db.execute("insert into timeline values(0,?)",(rid,))
        db.execute("insert into head values(0,?)",(rid,))
    return db

def current(db):
    body=db.execute("select body from head join timeline on cursor=pos join revision using(id)").fetchone()[0]
    return json.loads(body)

def edit(db,label,mutate):
    with db:
        db.execute("begin immediate")
        p=current(db)
        before=dict(p)
        old=json.loads(json.dumps(before))
        mutate(p)
        changes=[dict(v=1,section=k,before=old.get(k),after=p.get(k)) for k in sorted(old.keys()|p.keys()) if old.get(k)!=p.get(k)]
        if not changes: return
        pos=db.execute("select cursor from head").fetchone()[0]+1
        rid=str(uuid4())
        db.execute("delete from timeline where pos>=?",(pos,))
        db.execute("insert into revision values(?,?,?,?)",(rid,label,json.dumps(changes),json.dumps(p)))
        db.execute("insert into timeline values(?,?)",(pos,rid))
        db.execute("update head set cursor=?",(pos,))

def move(db,direction):
    if direction not in (-1,1): raise ValueError("One step required")
    with db:
        return db.execute("update head set cursor=cursor+? where cursor+? in (select pos from timeline)",(direction,direction)).rowcount==1

def save(db):
    with db:
        db.execute("update head set saved=(select id from timeline where pos=cursor)")

def embed(folder,blob):
    h=digest(blob)
    path=folder/"media"/h
    with tempfile.NamedTemporaryFile(dir=path.parent,delete=False) as f:
        tmp=Path(f.name)
        f.write(blob)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp,path)
    return dict(mode="embedded",sha256=h)

def required(db):
    names=set()
    for body, in db.execute("select body from revision"):
        for r in json.loads(body)["resources"].values():
            if r["mode"]=="embedded":
                h=r["sha256"]
                if not re.fullmatch("[0-9a-f]{64}",h): raise ValueError("Bad resource hash")
                names.add("media/"+h)
    return names

def pack(folder,out):
    with tempfile.TemporaryDirectory(dir=out.parent) as stage:
        stage=Path(stage)
        src=connect(folder)
        dst=sqlite3.connect(stage/NAME)
        try:
            src.backup(dst)
            names=required(dst)
        finally:
            dst.close()
            src.close()
        archive=stage/"portable.zip"
        with ZipFile(archive,"x",ZIP_DEFLATED) as z:
            hashes={}
            for name in sorted(names|{NAME}):
                blob=((stage if name==NAME else folder)/name).read_bytes()
                hashes[name]=digest(blob)
                if name in names and name!="media/"+hashes[name]: raise ValueError("Media corrupt")
                z.writestr(name,blob)
            z.writestr("manifest.json",json.dumps(hashes))
        os.link(archive,out)

def unpack(path,out):
    if out.exists(): raise FileExistsError(out)
    with tempfile.TemporaryDirectory(dir=out.parent) as stage:
        work=Path(stage)/"work"
        work.mkdir()
        (work/"media").mkdir()
        with ZipFile(path) as z:
            names=z.namelist()
            if len(names)!=len(set(names)) or len(names)>4096 or sum(e.file_size for e in z.infolist())>128*1024**2:
                raise ValueError("Invalid package size or duplicate entries")
            if any(n not in ("manifest.json",NAME) and not re.fullmatch("media/[0-9a-f]{64}",n) for n in names):
                raise ValueError("Unexpected package path")
            manifest=json.loads(z.read("manifest.json"))
            if set(manifest)!=(set(names)-{"manifest.json"}) or NAME not in manifest: raise ValueError("Incomplete manifest")
            for n,h in manifest.items():
                blob=z.read(n)
                if digest(blob)!=h or (n!=NAME and n!="media/"+h): raise ValueError("Digest mismatch")
                (work/n).write_bytes(blob)
        db=connect(work)
        try:
            if db.execute("pragma integrity_check").fetchone()!=("ok",) or required(db)|{NAME}!=set(manifest):
                raise ValueError("Inconsistent project")
            current(db)
        finally:
            db.close()
        work.rename(out)
