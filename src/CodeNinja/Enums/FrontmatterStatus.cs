namespace CodeNinja.Enums;

/// <summary>Whether a text starts with a complete frontmatter block.</summary>
public enum FrontmatterStatus
{
    /// <summary>The block opens and closes.</summary>
    Found,

    /// <summary>The first line is not <c>---</c>.</summary>
    Missing,

    /// <summary>The block opens, but no line closes it.</summary>
    Unclosed
}
