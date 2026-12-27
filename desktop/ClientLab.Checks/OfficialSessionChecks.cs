using System.Security.Cryptography;
using System.Text;
using NosCore.ClientLab.Launcher.Services;

/// <summary>
/// Exercises the official-client session import without DPAPI or the real Gameforge client: a hand-built SQLite cookie
/// database proves the minimal reader, and a locally AES-256-GCM-encrypted "v10" value proves the cookie decryptor.
/// </summary>
internal static class OfficialSessionChecks
{
    private static void Check(bool condition, string error) { if (!condition) throw new Exception(error); }

    public static void Run()
    {
        var host = "client-frontend.gameforge.com";
        var key = RandomNumberGenerator.GetBytes(32);
        var guid = "12345678-9abc-def0-1234-56789abcdef0";
        var framed = FrameV10(key, Encoding.ASCII.GetBytes(guid));

        Check(GameforgeOfficialClientSession.DecryptCookieV10(framed, key, host) == guid, "A framed v10 cookie did not decrypt back to the original token.");
        var hashed = FrameV10(key, [.. SHA256.HashData(Encoding.UTF8.GetBytes(host)), .. Encoding.ASCII.GetBytes(guid)]);
        Check(GameforgeOfficialClientSession.DecryptCookieV10(hashed, key, host) == guid, "The host hash Chromium 130 puts before the value was read as part of the token.");
        var tampered = (byte[])framed.Clone();
        tampered[^1] ^= 0xff;
        Check(GameforgeOfficialClientSession.DecryptCookieV10(tampered, key, host) is null, "A tampered GCM tag was accepted.");
        Check(GameforgeOfficialClientSession.DecryptCookieV10(framed[..10], key, host) is null, "A truncated v10 value was accepted.");
        Check(GameforgeOfficialClientSession.DecryptCookieV10(framed, RandomNumberGenerator.GetBytes(32), host) is null, "A v10 value decrypted under the wrong key.");
        Check(GameforgeOfficialClientSession.DecryptCookieV10(Encoding.ASCII.GetBytes("v11").Concat(framed[3..]).ToArray(), key, host) is null, "A non-v10 prefix was accepted.");

        var decoy1 = RandomNumberGenerator.GetBytes(40);
        var decoy2 = RandomNumberGenerator.GetBytes(48);
        var database = BuildCookieDatabase(host, framed, decoy1, decoy2);

        var found = GameforgeOfficialClientSession.FindCookie(database, host, "gf-token-production");
        Check(found is not null && found.SequenceEqual(framed), "FindCookie did not return the target cookie's encrypted value.");
        Check(GameforgeOfficialClientSession.DecryptCookieV10(found!, key, host) == guid, "The cookie read back from the database did not decrypt to the token.");
        Check(GameforgeOfficialClientSession.FindCookie(database, host, "missing-cookie") is null, "FindCookie matched a name that is not present.");
        Check(GameforgeOfficialClientSession.FindCookie(database, "missing.example.com", "gf-token-production") is null, "FindCookie matched a host that is not present.");
        Check(GameforgeOfficialClientSession.FindCookie([1, 2, 3], host, "gf-token-production") is null, "FindCookie accepted bytes that are not a SQLite file.");

        Console.WriteLine("PASS: official-client v10 cookie decryption (round-trip, tampered tag, truncation, wrong key, bad prefix) and the minimal SQLite cookie reader (target, missing name, missing host, non-SQLite input).");
    }

    private static byte[] FrameV10(byte[] key, byte[] plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plaintext, ciphertext, tag);
        return [.. "v10"u8.ToArray(), .. nonce, .. ciphertext, .. tag];
    }

    // --- A minimal, valid SQLite 3 database with a cookies table, written in the layout FindCookie parses. ---

    private static byte[] BuildCookieDatabase(string targetHost, byte[] targetValue, byte[] decoy1, byte[] decoy2)
    {
        const int pageSize = 4096;
        var cookiePage = BuildLeafPage(pageSize, 0,
        [
            BuildLeafCell(1, BuildRecord(["other.example.com", "gf-token-production", decoy1])),
            BuildLeafCell(2, BuildRecord([targetHost, "gf-token-production", targetValue])),
            BuildLeafCell(3, BuildRecord([targetHost, "other-cookie", decoy2])),
        ]);
        var masterPage = BuildLeafPage(pageSize, 100,
        [
            BuildLeafCell(1, BuildRecord(["table", "cookies", "cookies", 2L,
                "CREATE TABLE cookies(host_key TEXT NOT NULL, name TEXT NOT NULL, encrypted_value BLOB DEFAULT '')"])),
        ]);
        WriteDbHeader(masterPage, pageSize);
        return [.. masterPage, .. cookiePage];
    }

    private static void WriteDbHeader(byte[] page, int pageSize)
    {
        Encoding.ASCII.GetBytes("SQLite format 3\0").CopyTo(page, 0);
        page[16] = (byte)(pageSize >> 8); page[17] = (byte)pageSize;
        page[18] = 1; page[19] = 1; page[21] = 64; page[22] = 32; page[23] = 32;
        page[27] = 1;      // file change counter
        page[31] = 2;      // database size in pages
        page[59] = 1;      // text encoding: UTF-8
    }

    private static byte[] BuildLeafPage(int pageSize, int headerOffset, List<byte[]> cells)
    {
        var page = new byte[pageSize];
        var contentStart = pageSize;
        var offsets = new List<int>();
        foreach (var cell in cells)
        {
            contentStart -= cell.Length;
            cell.CopyTo(page, contentStart);
            offsets.Add(contentStart);
        }
        page[headerOffset] = 0x0d;
        page[headerOffset + 3] = (byte)(cells.Count >> 8); page[headerOffset + 4] = (byte)cells.Count;
        page[headerOffset + 5] = (byte)(contentStart >> 8); page[headerOffset + 6] = (byte)contentStart;
        var pointer = headerOffset + 8;
        foreach (var offset in offsets)
        {
            page[pointer++] = (byte)(offset >> 8); page[pointer++] = (byte)offset;
        }
        return page;
    }

    private static byte[] BuildLeafCell(long rowid, byte[] record)
    {
        var cell = new List<byte>();
        WriteVarint(cell, record.Length);
        WriteVarint(cell, rowid);
        cell.AddRange(record);
        return cell.ToArray();
    }

    private static byte[] BuildRecord(object[] values)
    {
        var serials = new List<byte>();
        var body = new List<byte>();
        foreach (var value in values)
            switch (value)
            {
                case string text:
                    var utf8 = Encoding.UTF8.GetBytes(text);
                    WriteVarint(serials, 13 + 2L * utf8.Length); body.AddRange(utf8); break;
                case byte[] blob:
                    WriteVarint(serials, 12 + 2L * blob.Length); body.AddRange(blob); break;
                case long number:
                    WriteVarint(serials, 6);
                    for (var i = 7; i >= 0; i--) body.Add((byte)(number >> (i * 8)));
                    break;
                default: throw new Exception("Unsupported record value.");
            }
        var headerLength = serials.Count + 1;
        while (VarintSize(headerLength) + serials.Count != headerLength) headerLength = VarintSize(headerLength) + serials.Count;
        var record = new List<byte>();
        WriteVarint(record, headerLength);
        record.AddRange(serials);
        record.AddRange(body);
        return record.ToArray();
    }

    private static int VarintSize(long value) { var scratch = new List<byte>(); WriteVarint(scratch, value); return scratch.Count; }

    private static void WriteVarint(List<byte> output, long value)
    {
        var v = (ulong)value;
        if (v <= 0x7f) { output.Add((byte)v); return; }
        var groups = new List<byte>();
        do { groups.Add((byte)(v & 0x7f)); v >>= 7; } while (v != 0);
        for (var i = groups.Count - 1; i >= 0; i--) output.Add((byte)(groups[i] | (i == 0 ? 0 : 0x80)));
    }
}
