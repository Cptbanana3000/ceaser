namespace Caesar.App.Models;

public enum TranscriptSource
{
    User,
    Agent,
    Tool,
    System
}

public sealed class TranscriptEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public TranscriptSource Source { get; init; }
    public string Text { get; set; } = string.Empty;
    public string TimeFormatted => Timestamp.ToString("HH:mm:ss");
    public string SourceLabel => Source switch
    {
        TranscriptSource.User => "YOU",
        TranscriptSource.Agent => "CSR",
        TranscriptSource.Tool => "ACT",
        _ => "SYS"
    };
}
