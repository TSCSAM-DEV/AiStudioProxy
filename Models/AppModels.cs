namespace AiStudioProxy.Models;

public sealed class GoogleAccount
{
    public string Id { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Backend { get; set; } = "androidstudio";
    public string CredentialsPath { get; set; } = string.Empty;
    public string AddedAt { get; set; } = string.Empty;
    public string? LastUsed { get; set; }
    public bool IsEnabled { get; set; } = true;

    public string Label => !string.IsNullOrWhiteSpace(Email)
        ? Email
        : !string.IsNullOrWhiteSpace(Name)
            ? Name
            : "Google account " + Id[..Math.Min(6, Id.Length)];

    public string Initials
    {
        get
        {
            var source = !string.IsNullOrWhiteSpace(Name) ? Name : Label;
            var parts = source.Split(new[] { ' ', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 0) return "A";
            if (parts.Length == 1) return parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant();

            return string.Concat(parts[0][0], parts[1][0]).ToUpperInvariant();
        }
    }

    public string AddedDisplay => DateTimeOffset.TryParse(AddedAt, out var when)
        ? when.ToLocalTime().ToString("yyyy-MM-dd")
        : "unknown";

    public string LastUsedDisplay => DateTimeOffset.TryParse(LastUsed, out var when)
        ? when.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : "never";
}

public sealed class ModelQuota
{
    public string Model { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public double RemainingFraction { get; set; } = 1.0;
    public long RemainingTokens { get; set; }
    public long TotalTokens { get; set; }
    public DateTimeOffset ResetTime { get; set; } = DateTimeOffset.UtcNow.AddHours(1);

    public double RemainingPercent => Math.Round(Math.Clamp(RemainingFraction, 0, 1) * 100, 1);

    public string Status => RemainingFraction switch
    {
        > 0.5 => "Healthy",
        >= 0.2 => "Low",
        _ => "Critical"
    };

    public string ResetDisplay => ResetTime.ToLocalTime().ToString("HH:mm");
}

public sealed class ProxyLogEntry
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public string Method { get; set; } = "POST";
    public string Path { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public string Model { get; set; } = string.Empty;
    public string Account { get; set; } = string.Empty;
    public int LatencyMs { get; set; }
    public long Tokens { get; set; }

    public string TimeDisplay => Timestamp.ToLocalTime().ToString("HH:mm:ss");
    public string TokensDisplay => Tokens > 0 ? Tokens.ToString("N0") : "-";
    public string LatencyDisplay => LatencyMs + " ms";
}
