using System.Runtime.InteropServices;

namespace PeriHub.Core.Devices.Earbuds;

/// <summary>Minimal blocking Bluetooth RFCOMM client over libc (the .NET runtime has no Bluetooth sockets).</summary>
internal sealed class RfcommSocket : IDisposable
{
    private const int AF_BLUETOOTH = 31, SOCK_STREAM = 1, BTPROTO_RFCOMM = 3, SOL_SOCKET = 1, SO_SNDTIMEO = 21, POLLIN = 1;
    private int _fd = -1;

    [StructLayout(LayoutKind.Sequential)] private struct PollFd { public int fd; public short events; public short revents; }
    [DllImport("libc", SetLastError = true)] private static extern int socket(int domain, int type, int protocol);
    [DllImport("libc", SetLastError = true)] private static extern int connect(int fd, byte[] addr, int len);
    [DllImport("libc", SetLastError = true)] private static extern int setsockopt(int fd, int level, int name, long[] val, int len);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte[] buf, nint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buf, nint count);
    [DllImport("libc", SetLastError = true)] private static extern int poll([In, Out] PollFd[] fds, ulong n, int timeoutMs);

    /// <summary>Connects (blocking, up to <paramref name="timeoutSeconds"/>); throws IOException when refused or busy.</summary>
    public static RfcommSocket Connect(string mac, int channel, int timeoutSeconds = 4)
    {
        var parts = mac.Split(':');
        if (parts.Length != 6) throw new ArgumentException("bad address");
        var addr = new byte[10];
        addr[0] = AF_BLUETOOTH; // sockaddr_rc: family (u16, little endian), bdaddr (reversed), channel
        for (int i = 0; i < 6; i++) addr[2 + i] = Convert.ToByte(parts[5 - i], 16);
        addr[8] = (byte)channel;

        var s = new RfcommSocket { _fd = socket(AF_BLUETOOTH, SOCK_STREAM, BTPROTO_RFCOMM) };
        if (s._fd < 0) throw new IOException($"socket failed (errno {Marshal.GetLastWin32Error()})");
        setsockopt(s._fd, SOL_SOCKET, SO_SNDTIMEO, [timeoutSeconds, 0], 16); // bounds connect()
        if (connect(s._fd, addr, addr.Length) < 0)
        {
            var errno = Marshal.GetLastWin32Error();
            s.Dispose();
            throw new IOException($"RFCOMM channel {channel}: errno {errno}");
        }
        return s;
    }

    public void Send(byte[] data)
    {
        var off = 0;
        while (off < data.Length)
        {
            var chunk = off == 0 ? data : data[off..];
            var n = write(_fd, chunk, chunk.Length);
            if (n <= 0) throw new IOException("RFCOMM write failed");
            off += (int)n;
        }
    }

    /// <summary>Returns what arrives within the timeout; an empty array means nothing came, null means the link closed.</summary>
    public byte[]? Receive(int timeoutMs)
    {
        var fds = new[] { new PollFd { fd = _fd, events = POLLIN } };
        if (poll(fds, 1, timeoutMs) <= 0) return [];
        var buf = new byte[1024];
        var n = read(_fd, buf, buf.Length);
        return n <= 0 ? null : buf[..(int)n];
    }

    public void Dispose()
    {
        if (_fd >= 0) { close(_fd); _fd = -1; }
    }
}
