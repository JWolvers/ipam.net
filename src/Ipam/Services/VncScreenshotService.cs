using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Ipam.Services;

/// <summary>
/// Minimal RFB (VNC) client that performs the handshake (security types "None" and
/// "VNC Authentication") and grabs one full framebuffer as a PNG screenshot.
/// Requests a 32bpp little-endian true-colour pixel format with raw encoding so no
/// exotic decoders are needed.
/// </summary>
public class VncScreenshotService
{
    public static Exception? LastError;

    public async Task<byte[]?> CaptureAsync(string host, int port, string? password, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(host, port, linked.Token);
            var stream = tcp.GetStream();

            // --- protocol version handshake ---
            var serverVersionBytes = await ReadExactAsync(stream, 12, linked.Token);
            var serverVersion = Encoding.ASCII.GetString(serverVersionBytes).TrimEnd();
            var replyVersion = string.CompareOrdinal(serverVersion, "RFB 003.008") >= 0 ? "RFB 003.008\n" : serverVersion + "\n";
            await WriteAsync(stream, Encoding.ASCII.GetBytes(replyVersion), linked.Token);

            // --- security types ---
            var nSec = (await ReadExactAsync(stream, 1, linked.Token))[0];
            if (nSec == 0)
            {
                var reasonLen = BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(stream, 4, linked.Token));
                var reason = Encoding.UTF8.GetString(await ReadExactAsync(stream, (int)reasonLen, linked.Token));
                throw new InvalidOperationException("VNC server refused connection: " + reason);
            }
            var types = await ReadExactAsync(stream, nSec, linked.Token);
            byte chosen;
            if (!string.IsNullOrEmpty(password) && types.Contains((byte)2)) chosen = 2;
            else if (types.Contains((byte)1)) chosen = 1;
            else if (types.Contains((byte)2)) chosen = 2;
            else throw new InvalidOperationException("No supported VNC security type offered: " + string.Join(",", types));
            await WriteAsync(stream, new[] { chosen }, linked.Token);

            if (chosen == 2)
            {
                if (string.IsNullOrEmpty(password))
                    throw new InvalidOperationException("VNC server requires a password (set one on the device or a default in Configuration).");
                var challenge = await ReadExactAsync(stream, 16, linked.Token);
                await WriteAsync(stream, VncDesEncrypt(password, challenge), linked.Token);
            }

            var secResult = BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(stream, 4, linked.Token));
            if (secResult != 0)
            {
                string reason = "authentication failed";
                if (string.CompareOrdinal(serverVersion, "RFB 003.008") >= 0)
                {
                    var reasonLen = BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(stream, 4, linked.Token));
                    reason = Encoding.UTF8.GetString(await ReadExactAsync(stream, (int)reasonLen, linked.Token));
                }
                throw new InvalidOperationException("VNC security result " + secResult + ": " + reason);
            }

            // --- ClientInit / ServerInit ---
            await WriteAsync(stream, new byte[] { 1 }, linked.Token); // shared
            var si = await ReadExactAsync(stream, 24, linked.Token);
            int w = BinaryPrimitives.ReadUInt16BigEndian(si.AsSpan(0, 2));
            int h = BinaryPrimitives.ReadUInt16BigEndian(si.AsSpan(2, 4));
            var nameLen = BinaryPrimitives.ReadUInt32BigEndian(si.AsSpan(20, 4));
            if (nameLen > 0 && nameLen < 65536)
                await ReadExactAsync(stream, (int)nameLen, linked.Token);
            if (w <= 0 || h <= 0 || w > 16384 || h > 16384)
                throw new InvalidOperationException($"Implausible framebuffer size {w}x{h}");

            // --- SetPixelFormat: 32bpp, depth 24, little-endian, true colour, RGB shifts 16/8/0 ---
            var pf = new byte[20];
            pf[4] = 32; pf[5] = 24; pf[6] = 0; pf[7] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(8, 2), 255);
            BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(10, 2), 255);
            BinaryPrimitives.WriteUInt16BigEndian(pf.AsSpan(12, 2), 255);
            pf[14] = 16; pf[15] = 8; pf[16] = 0;
            await WriteAsync(stream, pf, linked.Token);

            // --- SetEncodings: raw only ---
            var se = new byte[8];
            se[0] = 2;
            BinaryPrimitives.WriteUInt16BigEndian(se.AsSpan(2, 2), 1);
            BinaryPrimitives.WriteInt32BigEndian(se.AsSpan(4, 4), 0);
            await WriteAsync(stream, se, linked.Token);

            // --- FramebufferUpdateRequest (full, non-incremental) ---
            var framebuffer = await RequestFramebufferAsync(stream, w, h, linked.Token);

            // --- convert BGRA-ish (b,g,r,x) to RGBA and encode PNG (no external deps) ---
            var rgba = new byte[w * h * 4];
            for (int i = 0, j = 0; i < framebuffer.Length; i += 4, j += 4)
            {
                rgba[j] = framebuffer[i + 2];
                rgba[j + 1] = framebuffer[i + 1];
                rgba[j + 2] = framebuffer[i];
                rgba[j + 3] = 255;
            }
            return EncodePng(rgba, w, h);
        }
        catch (Exception ex)
        {
            LastError = ex;
            return null; // unreachable host, auth failure, protocol mismatch, timeout...
        }
    }

    private static async Task<byte[]> RequestFramebufferAsync(NetworkStream stream, int w, int h, CancellationToken ct)
    {
        var fb = new byte[w * h * 4];
        long covered = 0;
        while (covered < (long)w * h)
        {
            await WriteAsync(stream, UpdateRequest(w, h), ct);
            var msgType = (await ReadExactAsync(stream, 1, ct))[0];
            if (msgType == 0) // FramebufferUpdate
            {
                var hdr = await ReadExactAsync(stream, 3, ct);
                int nrects = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(1, 2));
                for (int r = 0; r < nrects; r++)
                {
                    var rh = await ReadExactAsync(stream, 12, ct);
                    int x = BinaryPrimitives.ReadUInt16BigEndian(rh.AsSpan(0, 2));
                    int y = BinaryPrimitives.ReadUInt16BigEndian(rh.AsSpan(2, 2));
                    int rw = BinaryPrimitives.ReadUInt16BigEndian(rh.AsSpan(4, 2));
                    int rhh = BinaryPrimitives.ReadUInt16BigEndian(rh.AsSpan(6, 2));
                    int enc = BinaryPrimitives.ReadInt32BigEndian(rh.AsSpan(8, 4));
                    if (enc == 0) // raw
                    {
                        var data = await ReadExactAsync(stream, rw * rhh * 4, ct);
                        for (int row = 0; row < rhh; row++)
                            Array.Copy(data, row * rw * 4, fb, ((y + row) * w + x) * 4, rw * 4);
                        covered += (long)rw * rhh;
                    }
                    else if (enc == -239) // DesktopSize pseudo-encoding: resize and start over
                    {
                        w = rw; h = rhh;
                        fb = new byte[w * h * 4];
                        covered = 0;
                        break;
                    }
                    else
                    {
                        throw new InvalidOperationException("Unsupported VNC encoding " + enc);
                    }
                }
            }
            else if (msgType == 1) // SetColourMapEntries
            {
                var h2 = await ReadExactAsync(stream, 5, ct);
                int nColours = BinaryPrimitives.ReadUInt16BigEndian(h2.AsSpan(3, 2));
                await ReadExactAsync(stream, nColours * 6, ct);
            }
            else if (msgType == 2) // Bell
            {
                // nothing
            }
            else if (msgType == 3) // ServerCutText
            {
                var len = BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(stream, 4, ct));
                await ReadExactAsync(stream, (int)len, ct);
            }
            else
            {
                throw new InvalidOperationException("Unexpected VNC message type " + msgType);
            }
        }
        return fb;
    }

    private static byte[] UpdateRequest(int w, int h)
    {
        var req = new byte[10];
        req[0] = 3; // FramebufferUpdateRequest
        req[1] = 0; // non-incremental
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(6, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(8, 2), (ushort)h);
        return req;
    }

    /// <summary>VNC auth: DES-encrypt the 16-byte challenge with the bit-reversed password key.</summary>
    private static byte[] VncDesEncrypt(string password, byte[] challenge)
    {
        var key = new byte[8];
        var pw = Encoding.ASCII.GetBytes(password);
        for (int i = 0; i < Math.Min(8, pw.Length); i++)
            key[i] = ReverseBits(pw[i]);

        using var des = DES.Create();
        des.Mode = CipherMode.ECB;
        des.Padding = PaddingMode.None;
        des.Key = key;
        using var enc = des.CreateEncryptor();
        var result = new byte[16];
        enc.TransformBlock(challenge, 0, 8, result, 0);
        enc.TransformBlock(challenge, 8, 8, result, 8);
        return result;
    }

    private static byte ReverseBits(byte b)
    {
        b = (byte)((b & 0xF0) >> 4 | (b & 0x0F) << 4);
        b = (byte)((b & 0xCC) >> 2 | (b & 0x33) << 2);
        b = (byte)((b & 0xAA) >> 1 | (b & 0x55) << 1);
        return b;
    }

    /// <summary>Minimal PNG encoder (8-bit RGBA, filter 0, zlib via ZLibStream).</summary>
    private static byte[] EncodePng(byte[] rgba, int w, int h)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }); // PNG signature

        var ihdr = new byte[13];
        WriteBE32(ihdr, 0, w);
        WriteBE32(ihdr, 4, h);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // colour type RGBA
        WriteChunk(ms, "IHDR", ihdr);

        var raw = new byte[(w * 4 + 1) * h];
        for (int y = 0; y < h; y++)
        {
            raw[y * (w * 4 + 1)] = 0; // filter: none
            Array.Copy(rgba, y * w * 4, raw, y * (w * 4 + 1) + 1, w * 4);
        }
        using (var zipped = new MemoryStream())
        {
            using (var z = new ZLibStream(zipped, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            WriteChunk(ms, "IDAT", zipped.ToArray());
        }
        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBE32(len, 0, data.Length);
        s.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        var crc = new byte[4];
        WriteBE32(crc, 0, (int)Crc32(typeBytes, data));
        s.Write(crc);
    }

    private static void WriteBE32(byte[] buf, int off, int v)
    {
        buf[off] = (byte)(v >> 24);
        buf[off + 1] = (byte)(v >> 16);
        buf[off + 2] = (byte)(v >> 8);
        buf[off + 3] = (byte)v;
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? poly ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        uint crc = 0xFFFFFFFFu;
        foreach (var by in a) crc = table[(crc ^ by) & 0xFF] ^ (crc >> 8);
        foreach (var by in b) crc = table[(crc ^ by) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int n, CancellationToken ct)
    {
        var buf = new byte[n];
        int off = 0;
        while (off < n)
        {
            int read = await stream.ReadAsync(buf.AsMemory(off, n - off), ct);
            if (read == 0) throw new EndOfStreamException("VNC server closed the connection");
            off += read;
        }
        return buf;
    }

    private static async Task WriteAsync(NetworkStream stream, byte[] data, CancellationToken ct) =>
        await stream.WriteAsync(data, ct);
}
