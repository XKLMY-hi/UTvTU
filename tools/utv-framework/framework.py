"""Independent UTV interchange sketch. Only explicitly supported profiles are accepted."""
from collections import defaultdict, deque
from configparser import ConfigParser
from copy import deepcopy
from pathlib import Path
from typing import Protocol
from uuid import uuid4
import mido
import yaml

def uid():
    return str(uuid4())

class Adapter(Protocol):
    version: int
    def read(self, path, report): ...

def document(ppq=480):
    master = uid()
    return dict(schema=3,id=uid(),ppq=ppq,tempos=[(0,120)],meters=[(0,4,4)],
                tracks={},order=[],clips={},sources={},resources={},automation={},
                mixer=dict(master=master,channels={master:dict(role="master")},routes={},devices={}))

def add_track(p, name):
    channel,track,route=uid(),uid(),uid()
    p["tracks"][track]=dict(name=name,channel=channel)
    p["order"].append(track)
    p["mixer"]["channels"][channel]=dict(role="track")
    p["mixer"]["routes"][route]=dict(source=channel,target=p["mixer"]["master"],role="output")
    return track

def place(p, track, kind, notes, events=None, tick=0):
    source,clip=uid(),uid()
    p["sources"][source]=dict(kind=kind,notes=notes,events=events or [])
    p["clips"][clip]=dict(source=source,track=track,anchor="beat",tick=tick)
    return clip

def note(tick,length,pitch,**extra):
    if tick<0 or length<=0 or not 0<=pitch<=127:
        raise ValueError("Invalid note extent or pitch")
    return dict(id=uid(),tick=tick,length=length,pitch=pitch,**extra)

def issue(report,where,code,detail):
    report.append(dict(where=where,code=code,detail=detail))

def unknown(obj,keys,where,r):
    for key in sorted(set(obj)-set(keys)):
        issue(r,where,"unmapped",key)

class Midi:
    version=1
    def read(self,path,r):
        f=mido.MidiFile(path)
        if f.type==2 or f.ticks_per_beat<=0:
            raise ValueError("Independent sequences and SMPTE division unsupported")
        p=document(f.ticks_per_beat)
        p["original_midi_hex"]=Path(path).read_bytes().hex()
        tempos={0:120}
        meters={0:(4,4)}
        for index,track in enumerate(f.tracks):
            tick=0
            pending=defaultdict(deque)
            events,notes=[],[]
            for order,msg in enumerate(track):
                tick+=msg.time
                fields=msg.dict()
                del fields["time"]
                events.append(dict(tick=tick,order=order,message=fields))
                if msg.type=="set_tempo":
                    tempos[tick]=mido.tempo2bpm(msg.tempo)
                elif msg.type=="time_signature":
                    meters[tick]=(msg.numerator,msg.denominator)
                elif msg.type=="note_on" and msg.velocity:
                    pending[msg.channel,msg.note].append((tick,msg.velocity))
                elif msg.type in ("note_on","note_off"):
                    q=pending[msg.channel,msg.note]
                    if q:
                        start,velocity=q.popleft()
                        if tick>start:
                            notes.append(note(start,tick-start,msg.note,velocity=velocity,channel=msg.channel))
                        else:
                            issue(r,index,"zero-length","raw event retained")
                    else:
                        issue(r,index,"unpaired-off","raw event retained")
            if any(pending.values()):
                issue(r,index,"unpaired-on","raw event retained")
            place(p,add_track(p,track.name or f"MIDI {index+1}"),"midi",notes,events)
        p["tempos"]=sorted(tempos.items())
        p["meters"]=[(t,*m) for t,m in sorted(meters.items())]
        return p

def to_singing(p,track,lyric,r,channel=None):
    selected=[c for c in p["clips"].values() if c["track"]==track and p["sources"][c["source"]]["kind"]=="midi"]
    if not selected or not lyric:
        raise ValueError("Choose a MIDI track and a default lyric")
    target=add_track(p,"Singing")
    for c in selected:
        s=p["sources"][c["source"]]
        notes=[note(n["tick"],n["length"],n["pitch"],lyric=lyric) for n in s["notes"] if channel is None or n["channel"]==channel]
        place(p,target,"singing",notes,tick=c["tick"])
        issue(r,c["source"],"projection",dict(events=len(s["events"]),omitted="MIDI channel, velocity and raw events; original retained"))
    return target

class Ust:
    version=1
    def read(self,path,r):
        raw=Path(path).read_bytes()
        try:
            text=raw.decode("utf-8-sig")
        except UnicodeDecodeError:
            text=raw.decode("cp932")
        cfg=ConfigParser(interpolation=None)
        cfg.optionxform=str
        cfg.read_string(text)
        p=document()
        p["tempos"]=[(0,float(cfg["#SETTING"].get("Tempo",120)))]
        unknown(cfg["#SETTING"],["Tempo"],"#SETTING",r)
        t=0
        notes=[]
        for key in cfg:
            if key in ("DEFAULT","#SETTING","#TRACKEND"): continue
            if not key.lstrip("#").isdigit():
                issue(r,key,"unmapped-section",key)
                continue
            row=cfg[key]
            unknown(row,["Length","NoteNum","Lyric","Tempo"],key,r)
            if "Tempo" in row:
                p["tempos"].append((t,float(row["Tempo"])))
            length=int(row["Length"])
            if length<=0: raise ValueError("Nonpositive UST length")
            if row["Lyric"]!="R":
                notes.append(note(t,length,int(row["NoteNum"]),lyric=row["Lyric"]))
            t+=length
        place(p,add_track(p,"Voice"),"singing",notes)
        if not notes or t>notes[-1]["tick"]+notes[-1]["length"]:
            issue(r,"UST","trailing-rest","silent tail not represented")
        return p

class Ustx:
    version=1
    def read(self,path,r):
        data=yaml.safe_load(Path(path).read_text(encoding="utf-8-sig"))
        if str(data.get("ustx_version"))!="0.10" or "ustxp_version" in data:
            raise ValueError("Adapter requires clean USTX 0.10")
        unknown(data,["ustx_version","resolution","bpm","tempos","time_signatures","tracks","voice_parts"],"project",r)
        p=document(int(data.get("resolution",480)))
        p["tempos"]=[(x["position"],x["bpm"]) for x in data.get("tempos",[])] or [(0,data.get("bpm",120))]
        for x in data.get("tempos",[]): unknown(x,["position","bpm"],"tempo",r)
        if data.get("time_signatures"):
            sig=data["time_signatures"]
            if len(sig)!=1 or sig[0]["bar_position"]!=0:
                raise ValueError("USTX slice supports initial meter only")
            x=sig[0]
            unknown(x,["bar_position","beat_per_bar","beat_unit"],"meter",r)
            p["meters"]=[(0,x["beat_per_bar"],x["beat_unit"])]
        for t in data["tracks"]:
            unknown(t,["track_name"],"track",r)
            add_track(p,t.get("track_name","Voice"))
        for i,part in enumerate(data.get("voice_parts",[])):
            unknown(part,["track_no","position","notes"],f"part {i}",r)
            notes=[]
            for j,n in enumerate(part["notes"]):
                unknown(n,["position","duration","tone","lyric"],f"part {i}/note {j}",r)
                notes.append(note(n["position"],n["duration"],n["tone"],lyric=n["lyric"]))
            idx=part["track_no"]
            if not 0<=idx<len(p["order"]): raise ValueError("Invalid track index")
            place(p,p["order"][idx],"singing",notes,tick=part["position"])
        return p

ADAPTERS={".mid":Midi(),".midi":Midi(),".ust":Ust(),".ustx":Ustx()}

def import_file(path,report):
    return ADAPTERS[Path(path).suffix.lower()].read(path,report)

def export_voice(p,track,fmt,r):
    if fmt not in ("ust","ustx") or track not in p["tracks"]:
        raise ValueError("Select format and singing track")
    if p["ppq"]!=480: raise ValueError("Target expects 480 PPQ; explicit rescale required")
    notes=[]
    selected=False
    for ident,c in p["clips"].items():
        s=p["sources"][c["source"]]
        if c["track"]!=track or s["kind"]!="singing":
            issue(r,ident,"excluded-clip",s["kind"])
            continue
        selected=True
        if c["anchor"]!="beat": raise ValueError("Absolute clip requires tempo mapping")
        for n in s["notes"]:
            unknown(n,["id","tick","length","pitch","lyric"],n["id"],r)
            notes.append(dict(position=c["tick"]+n["tick"],duration=n["length"],tone=n["pitch"],lyric=n["lyric"]))
    if not selected: raise ValueError("No singing clip on selected track")
    issue(r,"project","projection","export omits mixer, automation, resources, IDs, history and clip boundaries")
    notes.sort(key=lambda n:n["position"])
    if fmt=="ustx":
        if len(p["meters"])!=1 or p["meters"][0][0]!=0: raise ValueError("Meter changes unsupported")
        _,beats,unit=p["meters"][0]
        for n in notes:
            if n["duration"] < 10:
                raise ValueError("OpenUtau would lengthen notes shorter than 10 ticks")
            n["pitch"] = dict(data=[dict(x=-40, y=0, shape="io"), dict(x=40, y=0, shape="io")], snap_first=True)
            n["vibrato"] = {"length": 0, "period": 175, "depth": 25, "in": 10, "out": 10}
        data=dict(ustx_version="0.10",time_signatures=[dict(bar_position=0,beat_per_bar=beats,beat_unit=unit)],
                  tempos=[dict(position=t,bpm=v) for t,v in p["tempos"]],
                  tracks=[dict(track_name=p["tracks"][track]["name"])],
                  voice_parts=[dict(position=0,track_no=0,notes=notes)])
        return yaml.safe_dump(data,allow_unicode=True,sort_keys=False).encode("utf8")
    if len(p["tempos"])!=1 or p["tempos"][0][0]!=0: raise ValueError("UST slice requires constant tempo")
    issue(r,"project","omitted-meter",p["meters"])
    lines=["[#SETTING]",f"Tempo={p['tempos'][0][1]}","Tracks=1"]
    idx=0
    end=0
    def block(length,pitch,lyric):
        nonlocal idx
        lines.extend([f"[#{idx:04d}]",f"Length={length}",f"Lyric={lyric}",f"NoteNum={pitch}"])
        idx+=1
    for n in notes:
        start=n["position"]
        if start<end: raise ValueError("UST requires monophonic selection")
        lyric=n["lyric"]
        if lyric=="R" or any(c in lyric for c in "\r\n"): raise ValueError("Unrepresentable lyric")
        if start>end: block(start-end,60,"R")
        block(n["duration"],n["tone"],lyric)
        end=start+n["duration"]
    return ("\r\n".join(lines+["[#TRACKEND]",""])).encode("cp932",errors="strict")
