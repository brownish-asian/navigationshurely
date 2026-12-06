namespace navigationshurely.models;

/// <summary>A single normalized verse read from an external Bible database.</summary>
public sealed record ImportedVerse(
    int BookId,
    int Chapter,
    int VerseNumber,
    string Text);
