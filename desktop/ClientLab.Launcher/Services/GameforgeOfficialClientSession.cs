using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NosCore.ClientLab.Launcher.Services;

/// <summary>
/// Imports the signed-in session that the official Gameforge client already holds, so ClientLab resumes it without a
/// password or CAPTCHA. The session bearer is the <c>gf-token-production</c> cookie for <c>client-frontend.gameforge.com</c>,
/// stored in the client's Chromium cookie database (a SQLite file) with an AES-256-GCM "v10" encrypted value whose key is
/// DPAPI-protected beside it. This is the same kind of token <see cref="GameforgeSignIn.ResumeAsync"/> already accepts.
///
/// The token is the user's real credential: it is never written to a log, a file, an exception message, or any
/// user-facing text. Every failure path returns null silently and the caller falls back to the ordinary sign-in. The
/// official client's data under %LOCALAPPDATA%\Gameforge4d is only ever read, shared with the running client, never written.
/// </summary>
public static class GameforgeOfficialClientSession
{
    private static readonly Regex TokenShape = new("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.Compiled);
    private const string CookieHost = "client-frontend.gameforge.com";
    private const string CookieName = "gf-token-production";

    /// <summary>Returns the official client's validated session token, or null if it cannot be read on this machine.</summary>
    public static string? TryReadToken()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return TryReadTokenCore(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
            or FormatException or SecurityException or NotSupportedException or JsonException or InvalidOperationException) { return null; }
    }

    private static string? TryReadTokenCore()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var clientRoot = Path.Combine(local, "Gameforge4d", "GameforgeClient");
        if (!Directory.Exists(clientRoot)) return null;

        // Several webcache-c* caches may exist; the client rewrites the one for the version it runs, so the newest wins.
        var cookieFile = Directory.EnumerateDirectories(clientRoot, "webcache*")
            .Select(directory => Path.Combine(directory, "Network", "Cookies"))
            .Where(File.Exists)
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault();
        if (cookieFile is null) return null;

        var keyFile = Path.Combine(cookieFile.Directory!.Parent!.FullName, "LocalPrefs.json");
        if (!File.Exists(keyFile)) return null;

        var aesKey = ReadAesKey(ReadShared(keyFile));
        if (aesKey is null) return null;

        var encrypted = FindCookie(ReadShared(cookieFile.FullName), CookieHost, CookieName);
        if (encrypted is null) return null;

        var token = DecryptCookieV10(encrypted, aesKey, CookieHost);
        return token is not null && TokenShape.IsMatch(token) ? token : null;
    }

    /// <summary>Recovers the AES key from <c>LocalPrefs.json</c>: base64 <c>os_crypt.encrypted_key</c>, minus the
    /// "DPAPI" prefix, DPAPI-unprotected for the current user. Returns null on any mismatch.</summary>
    private static byte[]? ReadAesKey(byte[] localPrefsBytes)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var encoded = JsonNode.Parse(localPrefsBytes)?["os_crypt"]?["encrypted_key"]?.GetValue<string>();
        if (string.IsNullOrEmpty(encoded)) return null;
        var blob = Convert.FromBase64String(encoded);
        if (blob.Length <= 5 || Encoding.ASCII.GetString(blob, 0, 5) != "DPAPI") return null;
        var key = ProtectedData.Unprotect(blob[5..], null, DataProtectionScope.CurrentUser);
        return key.Length == 32 ? key : null;
    }

    /// <summary>
    /// Parses a Chromium "v10" <c>encrypted_value</c> (ASCII "v10" + 12-byte GCM nonce + ciphertext + 16-byte GCM tag)
    /// with AES-256-GCM and returns the plaintext as ASCII, or null on any format or authentication failure. Chromium 130
    /// and later put the SHA-256 of the cookie's host before the value.
    /// </summary>
    public static string? DecryptCookieV10(byte[] encryptedValue, byte[] aesKey, string host)
    {
        if (encryptedValue is null || aesKey is null || aesKey.Length != 32) return null;
        const int prefix = 3, nonceLength = 12, tagLength = 16;
        if (encryptedValue.Length < prefix + nonceLength + tagLength) return null;
        if (encryptedValue[0] != (byte)'v' || encryptedValue[1] != (byte)'1' || encryptedValue[2] != (byte)'0') return null;
        var nonce = encryptedValue[prefix..(prefix + nonceLength)];
        var cipherLength = encryptedValue.Length - prefix - nonceLength - tagLength;
        var ciphertext = encryptedValue[(prefix + nonceLength)..(prefix + nonceLength + cipherLength)];
        var tag = encryptedValue[(prefix + nonceLength + cipherLength)..];
        var plaintext = new byte[cipherLength];
        try
        {
            using var gcm = new AesGcm(aesKey, tagLength);
            gcm.Decrypt(nonce, ciphertext, tag, plaintext);
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException) { return null; }
        var hostHash = SHA256.HashData(Encoding.UTF8.GetBytes(host));
        return Encoding.ASCII.GetString(plaintext.AsSpan().StartsWith(hostHash) ? plaintext.AsSpan(hostHash.Length) : plaintext);
    }

    /// <summary>
    /// Minimal read-only SQLite reader that returns the <c>encrypted_value</c> blob of the <c>cookies</c> row whose
    /// <c>host_key</c> and <c>name</c> match, or null when it is absent, malformed, or would spill to an overflow page.
    /// </summary>
    public static byte[]? FindCookie(byte[] sqliteFileBytes, string host, string name)
    {
        try { return FindCookieCore(sqliteFileBytes, host, name); }
        catch (Exception error) when (error is IndexOutOfRangeException or ArgumentException
            or OverflowException or FormatException or InvalidOperationException) { return null; }
    }

    private static byte[]? FindCookieCore(byte[] db, string host, string name)
    {
        if (db.Length < 100 || Encoding.ASCII.GetString(db, 0, 15) != "SQLite format 3") return null;
        var pageSize = (db[16] << 8) | db[17];
        if (pageSize == 1) pageSize = 65536;
        if (pageSize < 512 || pageSize > 65536 || (pageSize & (pageSize - 1)) != 0) return null;
        var usable = pageSize - db[20];
        if (usable < 480) return null;

        // sqlite_master lives in the table b-tree rooted at page 1: columns type, name, tbl_name, rootpage, sql.
        var rootPage = -1;
        string? schema = null;
        foreach (var row in ReadTable(db, pageSize, usable, 1))
            if (row.Count >= 5 && AsText(row[0]) == "table" && AsText(row[1]) == "cookies")
            {
                rootPage = (int)AsInt(row[3]);
                schema = AsText(row[4]);
            }
        if (rootPage < 1 || schema is null) return null;

        var columns = ParseColumns(schema);
        int host_key = columns.IndexOf("host_key"), nameCol = columns.IndexOf("name"), value = columns.IndexOf("encrypted_value");
        if (host_key < 0 || nameCol < 0 || value < 0) return null;

        foreach (var row in ReadTable(db, pageSize, usable, rootPage))
        {
            if (row.Count <= Math.Max(host_key, Math.Max(nameCol, value))) continue;
            if (AsText(row[host_key]) == host && AsText(row[nameCol]) == name) return AsBlob(row[value]);
        }
        return null;
    }

    private readonly record struct Column(long Serial, byte[] Data);

    private static List<List<Column>> ReadTable(byte[] db, int pageSize, int usable, int rootPage)
    {
        var rows = new List<List<Column>>();
        WalkPage(db, pageSize, usable, rootPage, rows, new HashSet<int>(), 0);
        return rows;
    }

    private static void WalkPage(byte[] db, int pageSize, int usable, int pageNumber, List<List<Column>> rows, HashSet<int> visited, int depth)
    {
        if (pageNumber < 1 || depth > 64 || !visited.Add(pageNumber)) return;
        var pageStart = (long)(pageNumber - 1) * pageSize;
        if (pageStart + pageSize > db.Length) return;
        var baseOffset = (int)pageStart;
        var header = baseOffset + (pageNumber == 1 ? 100 : 0);
        var type = db[header];
        if (type != 0x0d && type != 0x05) return;
        var cellCount = (db[header + 3] << 8) | db[header + 4];
        var pointers = header + (type == 0x05 ? 12 : 8);

        if (type == 0x05)
        {
            for (var i = 0; i < cellCount; i++)
            {
                var cell = baseOffset + ((db[pointers + i * 2] << 8) | db[pointers + i * 2 + 1]);
                WalkPage(db, pageSize, usable, ReadBigEndian32(db, cell), rows, visited, depth + 1);
            }
            WalkPage(db, pageSize, usable, ReadBigEndian32(db, header + 8), rows, visited, depth + 1);
            return;
        }

        for (var i = 0; i < cellCount; i++)
        {
            var position = baseOffset + ((db[pointers + i * 2] << 8) | db[pointers + i * 2 + 1]);
            var payloadLength = ReadVarint(db, ref position);
            ReadVarint(db, ref position); // rowid
            // A tiny cookie row never overflows; skip any row that would, so the target cookie simply is not found.
            if (payloadLength <= 0 || payloadLength > usable - 35 || position + payloadLength > baseOffset + pageSize) continue;
            if (ParseRecord(db, position, (int)payloadLength) is { } record) rows.Add(record);
        }
    }

    private static List<Column>? ParseRecord(byte[] db, int offset, int length)
    {
        var position = offset;
        var headerLength = ReadVarint(db, ref position);
        if (headerLength < 1 || headerLength > length) return null;
        var headerEnd = offset + (int)headerLength;
        var serials = new List<long>();
        while (position < headerEnd) serials.Add(ReadVarint(db, ref position));
        var data = headerEnd;
        var end = offset + length;
        var columns = new List<Column>(serials.Count);
        foreach (var serial in serials)
        {
            var size = SerialSize(serial);
            if (size < 0 || data + size > end) return null;
            columns.Add(new Column(serial, db[data..(data + size)]));
            data += size;
        }
        return columns;
    }

    private static int SerialSize(long serial) => serial switch
    {
        0 or 8 or 9 => 0,
        1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 6, 6 => 8, 7 => 8,
        >= 12 when serial % 2 == 0 => (int)((serial - 12) / 2),
        >= 13 => (int)((serial - 13) / 2),
        _ => -1
    };

    private static string? AsText(Column column) => column.Serial >= 13 && column.Serial % 2 == 1 ? Encoding.UTF8.GetString(column.Data) : null;

    private static byte[]? AsBlob(Column column) => column.Serial >= 12 && column.Serial % 2 == 0 ? column.Data : null;

    private static long AsInt(Column column)
    {
        if (column.Serial == 8) return 0;
        if (column.Serial == 9) return 1;
        long result = 0;
        foreach (var b in column.Data) result = (result << 8) | b;
        var bits = column.Data.Length * 8;
        if (bits is > 0 and < 64 && (column.Data[0] & 0x80) != 0) result -= 1L << bits;
        return result;
    }

    private static long ReadVarint(byte[] db, ref int position)
    {
        long result = 0;
        for (var i = 0; i < 9; i++)
        {
            var b = db[position++];
            if (i == 8) return (result << 8) | b;
            result = (result << 7) | (byte)(b & 0x7f);
            if ((b & 0x80) == 0) return result;
        }
        return result;
    }

    private static int ReadBigEndian32(byte[] db, int offset) => (db[offset] << 24) | (db[offset + 1] << 16) | (db[offset + 2] << 8) | db[offset + 3];

    /// <summary>Column names in definition order from a <c>CREATE TABLE</c> statement, skipping table-level constraints.</summary>
    private static List<string> ParseColumns(string sql)
    {
        var names = new List<string>();
        var open = sql.IndexOf('(');
        if (open < 0) return names;
        var parts = new List<string>();
        int depth = 0, start = open + 1;
        for (var i = open; i < sql.Length; i++)
        {
            switch (sql[i])
            {
                case '(': if (++depth == 1) start = i + 1; break;
                case ')':
                    if (--depth == 0) { parts.Add(sql[start..i]); i = sql.Length; }
                    break;
                case ',': if (depth == 1) { parts.Add(sql[start..i]); start = i + 1; } break;
            }
        }
        foreach (var part in parts)
        {
            var token = FirstToken(part.Trim());
            if (token.Length == 0) continue;
            if (token.ToUpperInvariant() is "CONSTRAINT" or "PRIMARY" or "UNIQUE" or "CHECK" or "FOREIGN" or "KEY") continue;
            names.Add(token);
        }
        return names;
    }

    private static string FirstToken(string definition)
    {
        if (definition.Length == 0) return "";
        var quote = definition[0] switch { '"' => '"', '`' => '`', '[' => ']', _ => '\0' };
        if (quote != '\0')
        {
            var close = definition.IndexOf(quote, 1);
            return close < 0 ? "" : definition[1..close];
        }
        var end = 0;
        while (end < definition.Length && !char.IsWhiteSpace(definition[end]) && definition[end] != '(') end++;
        return definition[..end];
    }

    private static byte[] ReadShared(string path)
    {
        // The official client may be running and holding its database and prefs open.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
