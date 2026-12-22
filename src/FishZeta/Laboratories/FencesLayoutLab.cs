using FishZeta.Models;

namespace FishZeta.Concertante.Laboratories;

public enum DesktopHookEngineMode
{
    NativeStandard = 0,
    FencesLab = 1
}

/// <summary>
/// Coordinator for the experimental Fences-style desktop layout takeover route
/// implemented natively in FishZeta.Concertante (FishZeta::Concertante::Laboratories::FencesLayoutEngine).
/// </summary>
public static class FencesLayoutLab
{
    public const uint FlagLabFencesLayout = 8u;

    public static DesktopHookEngineMode ResolveMode(AppConfig config)
        => IsFencesRouteActive(config)
            ? DesktopHookEngineMode.FencesLab
            : DesktopHookEngineMode.NativeStandard;

    public static bool IsFencesRouteActive(AppConfig config)
        => config is { HideFencedNativeIcons: true, EnableLabFencesLayoutEngine: true };

    public static uint BuildProtocolFlags(bool hideFencedIcons, bool enableLabFencesLayout)
        => hideFencedIcons && enableLabFencesLayout ? FlagLabFencesLayout : 0u;
}
