namespace CodeNinja.Tools;

/// <summary>Backend output with its sensitive records removed: the kept output, and how many records were withheld.</summary>
public sealed record FilteredOutput(string Output, int Withheld);
