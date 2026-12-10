namespace PeriHub.Core.Devices.Earbuds;

/// <summary>
/// EarFun's variant of Qualcomm GAIA: FF, version, flags(0), payload length, vendor (u16), command (u16), payload.
/// Layout and command numbers follow the open-source Gadgetbridge implementation for the Air Pro 4.
/// </summary>
internal static class GaiaPacket
{
    public const ushort VendorClassic = 0x000A, VendorV3 = 0x001D;

    public static byte[] Encode(ushort command, byte[]? payload = null, ushort vendor = VendorClassic)
    {
        payload ??= [];
        var p = new byte[8 + payload.Length];
        p[0] = 0xFF; p[1] = 0x04; p[2] = 0x00; p[3] = (byte)payload.Length;
        p[4] = (byte)(vendor >> 8); p[5] = (byte)vendor;
        p[6] = (byte)(command >> 8); p[7] = (byte)command;
        payload.CopyTo(p, 8);
        return p;
    }

    /// <summary>Splits a received byte stream into (command, payload); answers carry the 0x8000 bit, which is removed here.</summary>
    public static List<(ushort Command, byte[] Payload)> Decode(List<byte> buffer)
    {
        var result = new List<(ushort, byte[])>();
        while (buffer.Count >= 8)
        {
            if (buffer[0] != 0xFF) { buffer.RemoveAt(0); continue; } // resync on garbage
            int len = buffer[3];
            if (buffer.Count < 8 + len) break; // rest of the packet not here yet
            var cmd = (ushort)(((buffer[6] << 8) | buffer[7]) & 0x7FFF);
            result.Add((cmd, buffer.GetRange(8, len).ToArray()));
            buffer.RemoveRange(0, 8 + len);
        }
        return result;
    }
}
