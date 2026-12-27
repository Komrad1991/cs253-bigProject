using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

record TelegramUser(long Id, string Name, bool Admin, bool Demo)
{
    public static TelegramUser? Verify(string raw, string token, HashSet<long> admins)
    {
        if (raw.Length is 0 or > 8192 || string.IsNullOrEmpty(token)) return null;
        var fields = QueryHelpers.ParseQuery(raw);
        if (fields.Values.Any(x => x.Count != 1) || !fields.Remove("hash", out var hash)
            || hash.ToString().Length != 64 || !fields.TryGetValue("user", out var user)
            || !long.TryParse(fields.GetValueOrDefault("auth_date"), out var stamp)) return null;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (stamp < now - 86400 || stamp > now + 30) return null;
        var payload = string.Join("\n", fields.OrderBy(k => k.Key, StringComparer.Ordinal)
            .Select(k => k.Key + "=" + k.Value));
        var key = HMACSHA256.HashData("WebAppData"u8, Encoding.UTF8.GetBytes(token));
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload));
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(hash.ToString()))) return null;
            using var doc = JsonDocument.Parse(user.ToString());
            var u = doc.RootElement;
            if (u.ValueKind != JsonValueKind.Object || !u.TryGetProperty("id", out var idEl)
                || !idEl.TryGetInt64(out var id) || id <= 0) return null;
            string Part(string field) => u.TryGetProperty(field, out var v) ? v.GetString() ?? "" : "";
            var name = (Part("first_name") + " " + Part("last_name")).Trim();
            return new(id, name.Length == 0 ? id.ToString() : name, admins.Contains(id), false);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
