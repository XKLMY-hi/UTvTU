using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.UTVocal;

public readonly record struct UTVControls(int Voice, int Style, int Layer, float Tension, float Effort,
    float Pressure, float Gender, float Breath, int Tail, int Inhale) {
    public static readonly Dictionary<string,UExpressionDescriptor> ByName = new UExpressionDescriptor[] {
        new("Style","uvs",false,new[]{"Natural","Growl *","Falsetto *","Mixed *","Belt","Breathy"}),
        new("Intensity","uvl",false,new[]{"Auto","Low","Medium","High"}),
        new("Tension","uvt",-100,100,0),
        new("Effort","uve",-100,100,0),
        new("Pressure","uvp",-100,100,0),
        new("Gender","uvg",-100,100,0),
        new("Breathiness","uvb",-100,100,0),
        new("Tail breath *","uvx",false,new[]{"Off","On"}),
        new("Inhale *","uvi",false,new[]{"Off","On"})
    }.ToDictionary(x=>x.abbr);
    // Project values outlive the installed singer. In particular, the current bank may
    // have fewer voices than the one used to record the edit.
    static readonly UExpressionDescriptor storedVoice = new("Voice", "uvc", 0, 31, 0);
    internal static bool TryStorageDescriptor(string key, out UExpressionDescriptor descriptor) {
        if (key == "uvc") {
            descriptor = storedVoice;
            return true;
        }
        return ByName.TryGetValue(key ?? "", out descriptor!);
    }
    internal static float? Read(UNote note, string key) {
        // This runs for each supported input of every note in a phrase snapshot.
        foreach (var exp in note.phonemeExpressions)
            if (exp.abbr == key && exp.index is null or 0) return exp.value;
        return null;
    }

    public static UTVControls From(UNote n) {
        if(n.phonemeExpressions is not {Count: >0}) return default;
        float Get(string id) => Read(n, id) ?? 0;
        return new((int)Get("uvc"),(int)Get("uvs"),(int)Get("uvl"),Get("uvt"),Get("uve"),Get("uvp"),
            Get("uvg"),Get("uvb"),(int)Get("uvx"),(int)Get("uvi"));
    }
    public void Write(BinaryWriter w) {
        w.Write(Voice); w.Write(Style); w.Write(Layer); w.Write(Tension); w.Write(Effort); w.Write(Pressure);
        w.Write(Gender); w.Write(Breath); w.Write(Tail); w.Write(Inhale);
    }
}
