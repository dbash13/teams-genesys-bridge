using System.Text;

namespace TeamsGenesysBridge.Security;

public static class LogSanitizer
{
    public static string Sanitize(string? value, int maxLength = 128)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "<empty>";
        }

        int limit = Math.Min(value.Length, maxLength);
        var builder = new StringBuilder(limit);

        for (int i = 0; i < value.Length && builder.Length < maxLength; i++)
        {
            char ch = value[i];
            if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.Length == 0 ? "<control-only>" : builder.ToString();
    }
}
