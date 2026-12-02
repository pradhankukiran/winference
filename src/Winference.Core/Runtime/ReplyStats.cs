namespace Winference.Core.Runtime;

/// <summary>A short line under a reply: speed, engine and hardware.</summary>
public static class ReplyStats
{
    /// <summary>Writing speed after the first word, in tokens per second.</summary>
    public static double? Rate(GenerationUsage? usage, int deltas, TimeSpan writing)
    {
        var tokens = usage?.CompletionTokens ?? deltas;
        var speed = usage?.DecodeTokensPerSecond ?? (writing.TotalSeconds > 0.05 && tokens > 1 ? (tokens - 1) / writing.TotalSeconds : (double?)null);
        return speed is { } value && double.IsFinite(value) && value > 0 ? value : null;
    }

    public static string Describe(GenerationUsage? usage, int deltas, TimeSpan writing, TimeSpan waiting, RuntimeSession? session)
    {
        var tokens = usage?.CompletionTokens ?? deltas;
        var speed = Rate(usage, deltas, writing);
        var parts = new List<string>();
        if (speed is { } value && double.IsFinite(value) && value > 0) parts.Add($"{value:0.#} tokens/s");
        parts.Add($"{tokens} tokens");
        parts.Add($"first word in {waiting.TotalSeconds:0.0}s");
        if (session is not null) parts.Add($"{session.Device} · {session.Engine}");
        return string.Join(" · ", parts);
    }
}
