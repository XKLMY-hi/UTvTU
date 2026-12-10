import mido
from pathlib import Path
p=Path("fixtures")
p.mkdir()
track=mido.MidiTrack()
f=mido.MidiFile(type=0,ticks_per_beat=480)
f.tracks.append(track)
track.append(mido.MetaMessage("set_tempo",tempo=500000))
for kind,t,fields in [
    ("note_on",0,dict(note=60,velocity=100)),("control_change",0,dict(control=1,value=84)),
    ("note_on",10,dict(note=60,velocity=87)),("note_off",10,dict(note=60)),
    ("note_off",20,dict(note=60)),("program_change",0,dict(program=9)),("pitchwheel",0,dict(pitch=120))]:
    track.append(mido.Message(kind,time=t,channel=2,**fields))
f.save(p/"phrase.mid")
(p/"melody.ust").write_bytes("[#SETTING]\nTempo=120\n[#0000]\nLength=120\nLyric=R\nNoteNum=60\n[#0001]\nLength=240\nLyric=あ\nNoteNum=62\nIntensity=90\n[#TRACKEND]\n".encode("cp932"))
(p/"melody.ustx").write_text('ustx_version: "0.10"\ntempos: [{position: 0, bpm: 120}]\ntracks: [{track_name: Vocal}]\nvoice_parts:\n- track_no: 0\n  position: 120\n  notes: [{position: 0, duration: 240, tone: 62, lyric: あ}]\n',encoding="utf8")
