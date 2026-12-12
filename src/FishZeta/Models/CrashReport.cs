namespace FishZeta.Models;

public static class CrashReportKind
{
    public const string UnhandledUiException = "UnhandledUiException";
    public const string UnhandledDomainException = "UnhandledDomainException";
    public const string AbnormalTermination = "AbnormalTermination";
}

public sealed class CrashReport
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Kind { get; set; } = CrashReportKind.AbnormalTermination;
    public string? ExceptionType { get; set; }
    public string? ExceptionMessage { get; set; }
    public int ProcessId { get; set; }
    public string AppVersion { get; set; } = string.Empty;
    public bool DesktopIconsRestored { get; set; }
    public bool ImmediateWarningShown { get; set; }
}

public sealed class ActiveSessionMarker
{
    public int ProcessId { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public string AppVersion { get; set; } = string.Empty;
}
