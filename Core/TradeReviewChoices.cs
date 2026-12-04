namespace TradeFoundry.Core;

/// <summary>A stored value and the words the review form shows for it.</summary>
public sealed record ReviewChoice(string Value, string Label);

/// <summary>The fixed choices behind the review's emotional state and entry, management and exit grades.</summary>
public static class TradeReviewChoices
{
    public static IReadOnlyList<ReviewChoice> EmotionalStates { get; } =
    [
        new("calm", "Calm"),
        new("confident", "Confident"),
        new("anxious", "Anxious"),
        new("fomo", "FOMO"),
        new("frustrated", "Frustrated"),
        new("bored", "Bored"),
        new("revenge", "Revenge"),
        new("tired", "Tired")
    ];

    /// <summary>A is the best; D means that part of the trade went wrong.</summary>
    public static IReadOnlyList<ReviewChoice> Grades { get; } =
    [
        new("A", "A · as planned"),
        new("B", "B · minor slip"),
        new("C", "C · clear mistake"),
        new("D", "D · went wrong")
    ];

    public static bool IsEmotionalState(string? value) => string.IsNullOrEmpty(value) || EmotionalStates.Any(choice => choice.Value == value);

    public static bool IsGrade(string? value) => string.IsNullOrEmpty(value) || Grades.Any(choice => choice.Value == value);

    public static string EmotionalStateLabel(string? value) => EmotionalStates.FirstOrDefault(choice => choice.Value == value)?.Label ?? string.Empty;

    /// <summary>A grade as a number, A = 4 down to D = 1, for averaging.</summary>
    public static int? GradePoints(string? value) => value switch
    {
        "A" => 4,
        "B" => 3,
        "C" => 2,
        "D" => 1,
        _ => null
    };

    /// <summary>The emotional states that usually mean the trade was not taken on its merits.</summary>
    public static bool IsReactiveState(string? value) => value is "fomo" or "frustrated" or "revenge" or "bored";
}

/// <summary>
/// Ordinary trade tags the Tags page can add in one step, so mistake costs can be broken down
/// without each trader inventing the names first. They are not a tag category: once added they
/// behave like any other tag and can be renamed, merged, archived, or deleted.
/// </summary>
public static class StarterMistakeTags
{
    public static IReadOnlyList<(string Name, string Description)> All { get; } =
    [
        ("Chased entry", "Mistake: entered late or past the planned price because the move was getting away."),
        ("No setup", "Mistake: took a trade that didn't match any of my setups."),
        ("Oversized", "Mistake: traded more contracts than my plan allows for this setup or this point in the day."),
        ("Moved stop", "Mistake: widened or removed the stop after entry."),
        ("Early exit", "Mistake: closed before the stop or target out of fear, not because the plan said to."),
        ("Late exit", "Mistake: stayed in after the exit signal, target, or stop should have taken me out."),
        ("Revenge trade", "Mistake: entered to win back a loss rather than because the setup was there."),
        ("Broke daily limit", "Mistake: kept trading after reaching my max daily loss or daily goal.")
    ];

    /// <summary>Whether a tag name is one of the starter mistake names, as the tag rules compare names.</summary>
    public static bool IsStarterName(string name)
    {
        var key = TagNames.Key(name);
        return All.Any(item => TagNames.Key(item.Name) == key);
    }
}
