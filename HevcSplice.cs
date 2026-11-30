using System.Buffers.Binary;
using System.IO;

namespace VideoCombinerGUI;

/// <summary>
/// Marks the first keyframe of a cut HEVC piece as a splice point. An open-GOP keyframe (CRA) continues the previous
/// frame numbering, so joining pieces out of order makes decoders output frames out of order (tested on iPhone
/// footage). HEVC's broken-link-access type (BLA) starts a new sequence; FFmpeg's hevcdec sets
/// <c>no_rasl_output_flag</c> for it. The piece's leading pictures are already gone, so the type is BLA_N_LP.
/// Only the 6-bit type in the NAL header changes; the file's size and layout stay the same.
/// </summary>
public static class HevcSplice
{
    private const int Cra = 21;
    private const int BlaNoLeadingPictures = 18;

    /// <summary>Patches the packet at <paramref name="position"/> of a file this app created.</summary>
    public static void MarkSplicePoint(string path, long position, int size)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var packet = new byte[size];
        file.Position = position;
        file.ReadExactly(packet);
        if (!Patch(packet)) return;
        file.Position = position;
        file.Write(packet);
    }

    /// <summary>
    /// Changes CRA slices in a packet of 4-byte length-prefixed NAL units to BLA_N_LP. Returns whether any changed;
    /// throws if the packet isn't laid out as expected, rather than writing to the wrong place.
    /// </summary>
    public static bool Patch(Span<byte> packet)
    {
        var changed = false;
        var i = 0;
        while (i < packet.Length)
        {
            if (packet.Length - i < 6) throw new InvalidDataException("Unexpected HEVC packet layout.");
            var length = BinaryPrimitives.ReadUInt32BigEndian(packet[i..]);
            if (length < 2 || length > packet.Length - i - 4) throw new InvalidDataException("Unexpected HEVC packet layout.");
            if (((packet[i + 4] >> 1) & 0x3F) == Cra)
            {
                packet[i + 4] = (byte)((packet[i + 4] & 0x81) | (BlaNoLeadingPictures << 1));
                changed = true;
            }
            i += 4 + (int)length;
        }
        return changed;
    }
}
