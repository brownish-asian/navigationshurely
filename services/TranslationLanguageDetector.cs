using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace navigationshurely.services;

/// <summary>
/// Provides conservative language identification for imported Bible text.
/// Legacy catalogue names and language fields remain the preferred source;
/// this detector is a fallback for files whose catalogue entry is missing or
/// marked as unspecified.
/// </summary>
internal static class TranslationLanguageDetector
{
    private sealed record LanguageProfile(string Name, HashSet<string> Words);

    private static readonly LanguageProfile[] Profiles =
    {
        Profile("English", "the and of to in he his shall unto said lord god was for that with they you be is from not have him this thy thou thee ye hath"),
        Profile("Spanish", "el la de que y en los del por para dios señor dijo su sus no con las todo es una un al como será esta estos aquella nuestro espíritu"),
        Profile("Portuguese", "o a de que e os do da em para com não senhor deus disse sua seu um uma por será está vocês aquele vós"),
        Profile("French", "le la de et les des du un une que qui pour avec seigneur dieu dit est dans son sa pas aux nous vous notre votre"),
        Profile("German", "der die das und von zu den dem ein eine nicht herr gott sprach mit ist werden sein euch ihr diese jener"),
        Profile("Dutch", "de het een van en in dat die op voor met heer god zeide niet zijn als was gij uwe hunner"),
        Profile("Italian", "il lo la di e che per del un una con signore dio disse non gli sono voi vostro questa"),
        Profile("Norwegian", "og det de en til som ikke han hun jeg herren gud sa skal med fra deres dette disse"),
        Profile("Swedish", "och det att i en som av för med inte han hon herre gud sade skall icke eder detta"),
        Profile("Afrikaans", "die en van is het dat vir met aan hulle wat nie here god gesê sal was julle hierdie daardie"),
        Profile("Indonesian", "dan yang di ke dari itu ini dengan tidak tuhan allah berkata mereka akan seorang kamu kalian kepada segala"),
        Profile("Tagalog", "ang ng mga sa at ay siya kaniyang kanyang ito niya diyos panginoon sinabi hindi ako ikaw tayo nila lahat nang kanila atin inyong"),
        Profile("Cebuano", "ang sa ug mga nga niini siya niadtong dios ginoo miingon dili kanila sila iyang mao ngadto kamo kini aduna"),
        Profile("Hiligaynon", "ang sang sa kag mga nga iya ini dios ginoo siling indi sila kita amon inyo diri"),
        Profile("Ilocano", "ti iti ken dagiti nga isu ni apo dios kinuna saan ket daytoy kayo kadagiti"),
        Profile("Kapampangan", "ing ning king reng at ya na kanita dios ginu sinabi karin ninu makananu"),
        Profile("Bikol", "an kan sa nin asin mga na iyo dios kagurangnan sinabi sinda kamo"),
        Profile("Waray", "an han ngan mga nga ha iya ngadto ginoo dios nagsiring diri hira kamo"),
        Profile("Pangasinan", "so nen ed ya tan saray say dios katawan inkuan sika sikato"),
        Profile("Chavacano", "el di de na ta con mga dios señor dijo kay este kosa ustedes"),
        Profile("Swahili", "na ya wa kwa katika ni kutoka hiyo wao mungu bwana alisema hakuna nyinyi wewe"),
        Profile("Latin", "et in de qui non est cum ad quod dominus deus dixit eius ecce autem enim")
    };

    public static bool TryInferFromName(
        string translationName,
        string? abbreviation,
        out string language)
    {
        string name = (translationName + " " + abbreviation).ToUpperInvariant();

        // Preserve explicitly stated target languages before looking at the
        // source-language names of works such as the Greek Septuagint.
        if (ContainsAny(name, "IN ENGLISH TRANSLATION", "ENGLISH TRANSLATION OF"))
            language = "English";
        // AOV is the legacy catalogue abbreviation for the Afrikaans version.
        else if (ContainsAny(name, "AOV", "AFRICAN BIBLE", "AFRIKAANS"))
            language = "Afrikaans";
        else if (ContainsAny(name, "BICOL"))
            language = "Bikol";
        else if (ContainsAny(name, "CEBUANO"))
            language = "Cebuano";
        else if (ContainsAny(name, "CHAVACANO"))
            language = "Chavacano";
        else if (ContainsAny(name, "CHINESE PINYIN"))
            language = "Chinese (Pinyin)";
        else if (ContainsAny(name, "CHINESE UNION VERSION - SIMPLIFIED"))
            language = "Chinese (Simplified)";
        else if (ContainsAny(name, "CHINESE UNION VERSION - TRADITION"))
            language = "Chinese (Traditional)";
        else if (ContainsAny(name, "CHINESE"))
            language = "Chinese";
        else if (ContainsAny(name, "DUTCH", "NETHERLANDS"))
            language = "Dutch";
        else if (ContainsAny(name, "FRENCH"))
            language = "French";
        else if (ContainsAny(name, "GERMAN", "ELBERFELDER", "LUTHER"))
            language = "German";
        else if (ContainsAny(name, "GREEK WESCOTT-HORT TRANSLITERATED"))
            language = "Greek (transliterated)";
        else if (ContainsAny(name, "GREEK"))
            language = "Greek";
        else if (ContainsAny(name, "HILIGAYNON"))
            language = "Hiligaynon";
        else if (ContainsAny(name, "ILOCANO"))
            language = "Ilocano";
        else if (ContainsAny(name, "INDONESIAN"))
            language = "Indonesian";
        else if (ContainsAny(name, "ITALIAN"))
            language = "Italian";
        else if (ContainsAny(name, "JAPANESE"))
            language = "Japanese";
        else if (ContainsAny(name, "LATIN"))
            language = "Latin";
        else if (ContainsAny(name, "NORWEGIAN"))
            language = "Norwegian";
        else if (ContainsAny(name, "PAMPANGO", "KAPAMPANGAN"))
            language = "Kapampangan";
        else if (ContainsAny(name, "PANGASIN"))
            language = "Pangasinan";
        else if (ContainsAny(name, "SWEDISH"))
            language = "Swedish";
        else if (ContainsAny(name, "SWAHILI"))
            language = "Swahili";
        else if (ContainsAny(name, "WARAY"))
            language = "Waray";
        else if (ContainsAny(name, "HAWAI'I PIDGIN", "HAWAIIAN PIDGIN"))
            language = "Hawai'i Pidgin";
        else if (ContainsAny(name, "TAGALOG", "PILIPINO", "FILIPINO", "BIBLIYANG", "ANG DATING BIBLIA", "MAGANDANG BALITA", "SAMBAYANANG"))
            language = "Tagalog";
        else
        {
            language = string.Empty;
            return false;
        }

        return true;
    }

    public static string? Detect(IEnumerable<string> sampleTexts)
    {
        ArgumentNullException.ThrowIfNull(sampleTexts);
        string sample = string.Join(" ", sampleTexts.Where(text => !string.IsNullOrWhiteSpace(text)));
        if (string.IsNullOrWhiteSpace(sample))
            return null;

        // Script detection is much more reliable than word scoring for these
        // writing systems. Kana distinguishes Japanese from Chinese Han text.
        int japaneseKana = sample.Count(character =>
            character is >= '\u3040' and <= '\u30ff');
        int han = sample.Count(character =>
            character is >= '\u3400' and <= '\u9fff');
        int greek = sample.Count(character => character is >= '\u0370' and <= '\u03ff');
        int hebrew = sample.Count(character => character is >= '\u0590' and <= '\u05ff');

        if (japaneseKana > 0)
            return "Japanese";
        if (han > 0)
            return "Chinese";
        if (greek > 0)
            return "Greek";
        if (hebrew > 0)
            return "Hebrew";

        string[] words = Regex.Matches(sample.ToLowerInvariant(), @"[\p{L}]+")
            .Cast<Match>()
            .Select(match => match.Value)
            .Where(word => word.Length >= 2)
            .ToArray();
        if (words.Length < 12)
            return null;

        var scores = Profiles
            .Select(profile => new
            {
                profile.Name,
                Score = words.Count(profile.Words.Contains),
                DistinctMatches = words.Distinct().Count(profile.Words.Contains)
            })
            .OrderByDescending(item => item.Score * 2 + item.DistinctMatches)
            .ToArray();

        if (scores.Length == 0)
            return null;

        int bestScore = scores[0].Score * 2 + scores[0].DistinctMatches;
        int secondScore = scores.Length > 1
            ? scores[1].Score * 2 + scores[1].DistinctMatches
            : 0;

        // Avoid confidently assigning a language from a handful of generic
        // words. Ambiguous samples remain Unknown for an explicit override.
        if (scores[0].DistinctMatches < 3 || bestScore < 9 || bestScore - secondScore < 2)
            return null;

        return scores[0].Name;
    }

    private static LanguageProfile Profile(string name, string words) =>
        new(name,
            new HashSet<string>(
                words.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                StringComparer.Ordinal));

    private static bool ContainsAny(string value, params string[] markers) =>
        markers.Any(marker => value.Contains(marker, StringComparison.Ordinal));
}
