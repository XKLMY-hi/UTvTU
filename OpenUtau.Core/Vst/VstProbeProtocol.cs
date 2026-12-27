using System;
using System.IO;

namespace OpenUtau.Core.Vst;

// Linked into vst_probe.exe so the isolated scanner and its reader agree on
// the maximum reply without adding a runtime dependency on the editor.
internal static class VstProbeProtocol {
    internal const int MetadataLimit = 64 * 1024;

    // The bridge truncates to capacity - 1 and terminates with NUL. Keep a
    // sentinel byte past the largest valid reply to distinguish truncation.
    internal static byte[] CreateBuffer() => new byte[MetadataLimit + 2];

    internal static bool TryWriteMetadata(byte[] buffer, Stream destination) {
        int count = Array.IndexOf(buffer, (byte)0);
        if (count < 0 || count > MetadataLimit) return false;
        destination.Write(buffer, 0, count);
        return true;
    }
}
