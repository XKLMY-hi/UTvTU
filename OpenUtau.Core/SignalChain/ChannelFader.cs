using System;

namespace OpenUtau.Core.SignalChain;

/// <summary>Stored track and master fader positions use the original nonlinear scale.
/// Bus gains, clip edits and automation offsets are already in dB.</summary>
public static class ChannelFader {
    public const double Minimum = -24;
    public const double Maximum = 12;
    const double Knee = -16;
    // The bottom stop is silence. Use the finite endpoint for typed input and movement.
    public const double EditMinimum = Minimum * 2 - Knee;

    public static double EditDb(double position) =>
        position <= Minimum ? EditMinimum : position < Knee ? 2 * position - Knee : position;

    public static double Position(double db) =>
        Math.Clamp(db < Knee ? (db + Knee) / 2 : db, Minimum, Maximum);

    public static float LinearGain(double position) =>
        position <= Minimum ? 0 : (float)MusicMath.DecibelToLinear(EditDb(position));
}
