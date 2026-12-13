namespace TwitchDropsBot.Core.Platform.Shared.Exceptions;

[Serializable]
public class NoBroadcasterOrNoCampaignLeft : System.Exception
{
    private const string DefaultMessage = "No broadcaster or campaign left.";

    public NoBroadcasterOrNoCampaignLeft() : base(DefaultMessage) { }
    public NoBroadcasterOrNoCampaignLeft(string message) : base(message) { }
    public NoBroadcasterOrNoCampaignLeft(string message, System.Exception inner) : base(message, inner) { }
    public NoBroadcasterOrNoCampaignLeft(string message, TimeSpan retryAfter) : base(message)
    {
        RetryAfter = retryAfter;
    }
    protected NoBroadcasterOrNoCampaignLeft(System.Runtime.Serialization.SerializationInfo info,
        System.Runtime.Serialization.StreamingContext context)
        : base(info, context)
    {
    }

    /// <summary>
    /// Suggested delay before the next attempt, used when there is nothing left to watch.
    /// </summary>
    public TimeSpan? RetryAfter { get; }
}
