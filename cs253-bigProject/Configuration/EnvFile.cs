using System.Text;

namespace TelegramMailMcp.Configuration;

/// <summary>A small, dependency-free parser for the subset of dotenv syntax used by this project.</summary>
public static class EnvFile
{
    public static IReadOnlyDictionary<string, string> Load(string path)
    {
        try
        {
            return Parse(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (ConfigurationException ex)
        {
            throw new ConfigurationException($"Файл {Path.GetFileName(path)}: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ConfigurationException($"Не удалось прочитать файл настроек {Path.GetFileName(path)}.");
        }
    }

    public static IReadOnlyDictionary<string, string> Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..].TrimStart();
            }

            var equals = line.IndexOf('=');
            if (equals <= 0)
            {
                throw new ConfigurationException($"строка {index + 1}: ожидается запись вида KEY=VALUE.");
            }

            var key = line[..equals].Trim();
            if (!IsValidKey(key))
            {
                throw new ConfigurationException($"строка {index + 1}: недопустимое имя переменной.");
            }

            var rawValue = line[(equals + 1)..].TrimStart();
            try
            {
                values[key] = ParseValue(rawValue);
            }
            catch (ConfigurationException ex)
            {
                throw new ConfigurationException($"строка {index + 1}, {key}: {ex.Message}");
            }
        }

        return values;
    }

    private static string ParseValue(string raw)
    {
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        var quote = raw[0];
        if (quote is '\'' or '"')
        {
            var value = new StringBuilder();
            var closing = false;
            for (var i = 1; i < raw.Length; i++)
            {
                var current = raw[i];
                if (current == quote)
                {
                    closing = true;
                    var rest = raw[(i + 1)..].TrimStart();
                    if (rest.Length > 0 && !rest.StartsWith('#'))
                    {
                        throw new ConfigurationException("лишние символы после закрывающей кавычки.");
                    }

                    break;
                }

                if (quote == '"' && current == '\\')
                {
                    if (i + 1 >= raw.Length)
                    {
                        throw new ConfigurationException("незавершённая escape-последовательность.");
                    }

                    var escaped = raw[++i];
                    value.Append(escaped switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '"' => '"',
                        '\\' => '\\',
                        _ => throw new ConfigurationException("неподдерживаемая escape-последовательность."),
                    });
                }
                else
                {
                    value.Append(current);
                }
            }

            if (!closing)
            {
                throw new ConfigurationException("не закрыта кавычка.");
            }

            return value.ToString();
        }

        // An unquoted '#' starts a comment only when it is preceded by whitespace.
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '#' && i > 0 && char.IsWhiteSpace(raw[i - 1]))
            {
                return raw[..i].TrimEnd();
            }
        }

        return raw.TrimEnd();
    }

    private static bool IsValidKey(string key)
    {
        if (key.Length == 0 || !(char.IsAsciiLetter(key[0]) || key[0] == '_'))
        {
            return false;
        }

        for (var i = 1; i < key.Length; i++)
        {
            if (!(char.IsAsciiLetterOrDigit(key[i]) || key[i] == '_'))
            {
                return false;
            }
        }

        return true;
    }
}
