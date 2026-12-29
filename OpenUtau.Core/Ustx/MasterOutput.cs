using System.IO;
using System.Text.Json.Serialization;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Ustx;

/// <summary>A default project starts at unity. Muting preserves the fader position.</summary>
public readonly record struct MasterOutput(
    [property: JsonRequired] double Position,
    [property: JsonRequired] bool Muted) {
    [JsonIgnore] public double Gain => Muted ? 0 : ChannelFader.LinearGain(Position);

    internal void Validate() {
        if (!double.IsFinite(Position) || Position is < ChannelFader.Minimum or > ChannelFader.Maximum)
            throw new InvalidDataException("Invalid master fader position.");
    }
}
