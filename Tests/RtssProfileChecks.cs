using EveCommandCenter.Services;
using EveCommandCenter.Models;

internal static partial class Program
{
    private static void CheckRtssProfiles()
    {
        Check(OverviewClientService.FormatRtssFps(0) == "— FPS", "Missing FPS sample is not presented as zero");
        Check(OverviewClientService.FormatRtssFps(double.NaN) == "— FPS", "Invalid FPS sample is unavailable");
        Check(OverviewClientService.FormatRtssFps(15).EndsWith(" FPS"), "Measured FPS uses explicit unit");
        Check(RtssMemoryReader.CalculateFps(1000, 2000, 15, 50000) == 15, "RTSS interval average preferred over instantaneous FPS");
        Check(RtssMemoryReader.CalculateFps(0, 0, 0, 50000) == 20, "RTSS instantaneous fallback");
        Check(RtssMemoryReader.CalculateFps(0, 0, 0, 0) == 0, "RTSS absent sample");
        Check(RtssMemoryReader.CalculateFps(uint.MaxValue - 499, 500, 15, 0) == 15, "RTSS timestamp rollover");
        Check(RtssProfileService.DescribeSample(double.NaN, 15) == "unavailable", "No RTSS sample cannot verify a cap");
        Check(RtssProfileService.DescribeSample(165, 0) == "unlimited", "Unlimited foreground has no target cap");
        Check(RtssProfileService.DescribeSample(16, 15).StartsWith("not above"), "Small FPS variation tolerated");
        Check(RtssProfileService.DescribeSample(24, 15).StartsWith("above"), "Large observed FPS overage flagged for review");
        Check(RtssProfileService.DescribeSample(30, 144).StartsWith("not above"), "FPS below a cap is not a limiter fault");
        var original = "[OSD]\r\nEnableOSD=1\r\n[Framerate]\r\nLimit=20\r\nPassiveWait=1\r\n[Hooking]\r\nHookDirectDraw=0\r\n";
        var merged = RtssProfileService.MergeLimiterSettings(original, 15, 0, 250);
        Check(RtssProfileService.ProfileMatches(merged, 15, 0, 250), "Merged RTSS profile matches requested limiter");
        Check(merged.Contains("EnableOSD=1") && merged.Contains("HookDirectDraw=0") && merged.Contains("PassiveWait=1"), "RTSS preserves unrelated profile settings");
        Check(!RtssProfileService.ProfileMatches(original, 15, 0, 250), "Old 20 FPS profile rejected");
        Check(!RtssProfileService.ProfileMatches(merged.Replace("Limit=0", "Limit=20"), 15, 0, 250), "Overwritten foreground cap rejected");
        Check(!RtssProfileService.ProfileMatches(merged.Replace("EnableIdleMode=1", ""), 15, 0, 250), "Missing idle key rejected");
        Check(RtssProfileService.ProfileMatches(RtssProfileService.MergeLimiterSettings("[OSD]\nEnableOSD=1", 15, 144, 250), 15, 144, 250), "Missing framerate section created");
        Check(RtssProfileService.ProfileMatches(RtssProfileService.MergeLimiterSettings(merged, 30, 144, 500), 30, 144, 500), "Reapply changes existing limiter keys");
        var defaults = new AppSettings();
        Check(defaults.ShowRtssFps, "FPS tile telemetry enabled by default");
        Check(defaults.RtssFpsLimit == 15 && defaults.RtssActiveFpsLimit == 0 && defaults.RtssIdleDelayMs == 250, "RTSS default configuration");
        foreach (int idle in new[] { 5, 10, 15, 30, 60, 240 })
        foreach (int active in new[] { 0, 30, 60, 144, 240, 1000 })
        foreach (int delay in new[] { 0, 250, 2000, 10000 })
        {
            var lines = RtssProfileService.GenerateProfileContent(idle, active, delay).Split('\n');
            Check(lines.Contains($"Limit={active}") && lines.Contains("EnableIdleMode=1") &&
                  lines.Contains($"IdleLimitTime={(long)Math.Round(1000000.0 / idle)}") &&
                  lines.Contains($"IdleModeDetectionDelay={delay}"), $"RTSS profile {idle}/{active}/{delay}");
        }
        foreach (var invalid in new[] { (0,0,250), (241,0,250), (15,-1,250), (15,1001,250), (15,0,-1), (15,0,10001) })
        {
            bool rejected = false;
            try { RtssProfileService.GenerateProfileContent(invalid.Item1, invalid.Item2, invalid.Item3); }
            catch (ArgumentOutOfRangeException) { rejected = true; }
            Check(rejected, "RTSS rejects invalid range " + invalid);
        }
    }
}
