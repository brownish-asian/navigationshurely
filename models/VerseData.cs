namespace navigationshurely.models;

/// <summary>
/// Immutable biblical content for one verse. Instances are shared by the
/// database cache; mutable UI state belongs to the Verse wrapper instead.
/// </summary>
public sealed record VerseData(
    int BookId,
    int Chapter,
    int VerseNumber,
    string TagalogText,
    string EnglishText);
