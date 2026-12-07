namespace DotMarc.Senders;

/// <summary>Singleton row (seeded <c>Id = 1</c>) for optional source suggestions. The API key lives in the secret
/// store under <see cref="ApiKeySecretKey"/>, never on this entity. Suggestions stay off until an admin turns them
/// on and stores an endpoint, a model name and a key. After that, every signed-in app user can ask.</summary>
public sealed class SourceSuggestionSettings
{
    public const string ApiKeySecretKey = "SourceSuggestions.ApiKey";

    public int Id { get; set; }

    /// <summary>Admin switch. Off means nobody can ask for a suggestion.</summary>
    public bool Enabled { get; set; }

    /// <summary>OpenAI-compatible base URL, such as https://api.openai.com/v1, or the full chat-completions URL.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The model name the provider expects.</summary>
    public string? Model { get; set; }

    public bool ApiKeyConfigured { get; set; }

    /// <summary>The daily automatic review of unreviewed senders (see SenderAutoReviewer). Off until an admin turns it on.</summary>
    public bool AutoReviewEnabled { get; set; }

    /// <summary>While on, the automatic review records what it would decide without saving any decision, so an admin can
    /// check its choices first. On by default.</summary>
    public bool AutoReviewPracticeMode { get; set; } = true;

    /// <summary>The most senders the automatic review asks the AI about in one run. Answers are reused for a week, so a
    /// high limit mainly costs on the first run, while it works through the backlog.</summary>
    public int AutoReviewMaxAiQuestions { get; set; } = DefaultMaxAiQuestions;

    public const int DefaultMaxAiQuestions = 1000;
    public const int MaxAiQuestionsLimit = 5000;

    /// <summary>True when an admin has turned suggestions on and stored everything a call needs.</summary>
    public bool IsReady() =>
        Enabled && !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Model) && ApiKeyConfigured;

    /// <summary>The Suggest button. Shown when a provider is connected and this person is a signed-in app user.
    /// The demo never counts as connected. Client portal users are not app users for this.</summary>
    public static bool ShowSuggest(bool providerReady, bool signedInAppUser) =>
        providerReady && signedInAppUser;
}
