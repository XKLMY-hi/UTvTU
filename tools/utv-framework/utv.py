"""CLI for the isolated project format."""
import argparse
import json
from pathlib import Path
from contextlib import closing
import framework as model
import storage

def main():
    cli=argparse.ArgumentParser()
    sub=cli.add_subparsers(dest="action",required=True)
    for action,names in {"import":["file","project"],"inspect":["project"],
                         "sing":["project","track","lyric"],"export":["project","track","output"],
                         "pack":["project","output"],"unpack":["file","project"],
                         "undo":["project"],"redo":["project"],"save":["project"]}.items():
        parser=sub.add_parser(action)
        for name in names: parser.add_argument(name,type=str if name in ("track","lyric") else Path)
        if action=="sing": parser.add_argument("--channel",type=int,choices=range(16))
    a=cli.parse_args()
    report=[]
    try:
        if a.action=="import":
            p=model.import_file(a.file,report)
            storage.create(a.project,p).close()
        elif a.action=="unpack": storage.unpack(a.file,a.project)
        elif a.action=="pack": storage.pack(a.project,a.output)
        else:
            with closing(storage.connect(a.project)) as db:
                if a.action=="inspect": print(json.dumps(storage.current(db),ensure_ascii=True,indent=2))
                elif a.action=="export":
                    fmt=a.output.suffix.lower().lstrip(".")
                    blob=model.export_voice(storage.current(db),a.track,fmt,report)
                    with a.output.open("xb") as stream: stream.write(blob)
                elif a.action=="sing":
                    storage.edit(db,"MIDI to singing",lambda p:model.to_singing(p,a.track,a.lyric,report,a.channel))
                elif a.action=="save": storage.save(db)
                else: print("moved:",storage.move(db,1 if a.action=="redo" else -1))
    except (ValueError,KeyError,UnicodeError,OSError) as e:
        report.append(dict(code="blocked",detail=str(e)))
        print(json.dumps(report,ensure_ascii=True))
        raise SystemExit(1)
    print(json.dumps(report,ensure_ascii=True))

if __name__=="__main__": main()
