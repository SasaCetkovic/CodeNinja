namespace TextStats;

/// <summary>Simple statistics over a piece of text.</summary>
public static class TextStatistics
{
    /// <summary>Number of whitespace-separated words; 0 for null, empty or whitespace-only text.</summary>
    public static int WordCount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        return text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    /// <summary>Number of characters, optionally excluding whitespace; 0 for null.</summary>
    public static int CharacterCount(string? text, bool includeWhitespace = true)
    {
        if (text is null)
        {
            return 0;
        }

        return includeWhitespace ? text.Length : text.Count(c => !char.IsWhiteSpace(c));
    }
}
