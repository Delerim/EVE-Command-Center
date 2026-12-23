using System;
using System.Diagnostics;
using System.IO;

namespace EveCommandCenter.Services;

/// <summary>
/// Generates an RTSS (RivaTuner Statistics Server) profile for exefile.exe.
/// Supports: (1) elevated subprocess for auto-install, (2) manual clipboard install.
/// Profile format matches the AHK pre-release exactly — uses IdleLimitTime for background FPS.
/// </summary>
public static class RtssProfileService
{
    private const string RtssDefaultPath = @"C:\Program Files (x86)\RivaTuner Statistics Server";
    private const string ProfileDirName = "Profiles";
    private const string ProfileFileName = "exefile.exe.cfg";

    /// <summary>Detects if RTSS is installed by looking for RTSS.exe.</summary>
    public static string GetDiagnostics(int idleFps, int activeFps, int delayMs)
    {
        var output = new System.Text.StringBuilder();
        var dir = GetInstallDir();
        if (dir == null || !File.Exists(Path.Combine(dir, "RTSS.exe"))) return "RTSS not installed.";
        output.AppendLine("RTSS version: " + FileVersionInfo.GetVersionInfo(Path.Combine(dir, "RTSS.exe")).FileVersion);
        output.AppendLine("RTSS running: " + (Process.GetProcessesByName("RTSS").Length > 0));
        output.AppendLine("Path: " + dir);
        output.AppendLine($"Requested: foreground {(activeFps == 0 ? "unlimited" : activeFps + " FPS")} · background {idleFps} FPS · delay {delayMs} ms");
        var profilePath = Path.Combine(dir, ProfileDirName, ProfileFileName);
        try
        {
            output.AppendLine("EVE profile on disk: " + (!File.Exists(profilePath) ? "missing; apply the profile" :
                ProfileMatches(File.ReadAllText(profilePath), idleFps, activeFps, delayMs) ? "matches requested limits" :
                "DIFFERS from requested limits; review and apply the profile"));
        }
        catch (Exception ex) { output.AppendLine("EVE profile on disk: unavailable (" + ex.Message + ")"); }
        output.AppendLine("\nObserved FPS (single RTSS reading; not proof of enforcement):");
        var samples = RtssMemoryReader.GetAllFps();
        var foreground = EveCommandCenter.Interop.User32.GetForegroundWindow();
        EveCommandCenter.Interop.User32.GetWindowThreadProcessId(foreground, out uint foregroundPid);
        var clients = Process.GetProcessesByName("exefile");
        if (clients.Length == 0) output.AppendLine("No running EVE clients; reopen EVE to verify.");
        foreach (var process in clients)
        {
            using (process)
            {
                var active = process.Id == foregroundPid;
                var fps = samples.TryGetValue(process.Id, out double sample) ? sample : double.NaN;
                var measured = double.IsFinite(fps) && fps > 0 ? $"{fps:F1} FPS" : "no sample";
                var cap = active ? activeFps : idleFps;
                output.AppendLine($"PID {process.Id}: {(active ? "foreground" : "background")} | {measured} | cap {(cap == 0 ? "unlimited" : cap + " FPS")} | {DescribeSample(fps, cap)}");
            }
        }
        output.AppendLine("Settings may put every EVE client in the background. Allow the configured delay and rerun diagnostics after focus settles. An above-cap sample is a review signal, not a confirmed limiter fault.");
        output.AppendLine("\nRaw Framerate configuration:");
        foreach (var name in new[] { "Global", "Global.cfg", ProfileFileName })
        {
            var path = Path.Combine(dir, ProfileDirName, name);
            output.AppendLine("\nProfile: " + name);
            try
            {
                if (!File.Exists(path)) { output.AppendLine("Missing"); continue; }
                bool section = false;
                foreach (var line in File.ReadLines(path))
                {
                    var value = line.Trim();
                    if (value.StartsWith("[")) section = value.Equals("[Framerate]", StringComparison.OrdinalIgnoreCase);
                    else if (section) output.AppendLine(value);
                }
            }
            catch (Exception ex) { output.AppendLine(ex.Message); }
        }
        return output.ToString();
    }

    internal static string DescribeSample(double fps, int cap)
    {
        if (!double.IsFinite(fps) || fps <= 0) return "unavailable";
        if (cap <= 0) return "unlimited";
        return fps > cap + Math.Max(2, cap * .1)
            ? "above requested cap; recheck"
            : "not above cap within tolerance";
    }

    public static bool IsInstalled()
    {
        var dir = GetInstallDir();
        bool found = dir != null && File.Exists(Path.Combine(dir, "RTSS.exe"));
        Debug.WriteLine($"[RTSS:Detect] {(found ? "✅" : "❌")} RTSS installed: {found}");
        return found;
    }

    /// <summary>Gets the RTSS install directory (checks default + Program Files + registry).</summary>
    public static string? GetInstallDir()
    {
        if (Directory.Exists(RtssDefaultPath)) return RtssDefaultPath;

        // Also check x64 Program Files
        var altPath = @"C:\Program Files\RivaTuner Statistics Server";
        if (Directory.Exists(altPath)) return altPath;

        // Check registry (WOW6432Node for 32-bit RTSS on 64-bit OS)
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Unwinder\RTSS");
            var regPath = key?.GetValue("InstallDir") as string;
            if (!string.IsNullOrEmpty(regPath) && File.Exists(Path.Combine(regPath, "RTSS.exe")))
                return regPath;
        }
        catch { /* registry not available */ }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Unwinder\RTSS");
            var regPath = key?.GetValue("InstallDir") as string;
            if (!string.IsNullOrEmpty(regPath) && File.Exists(Path.Combine(regPath, "RTSS.exe")))
                return regPath;
        }
        catch { /* registry not available */ }

        return null;
    }

    /// <summary>Gets the full path where the RTSS profile should be written.</summary>
    public static string? GetProfilePath()
    {
        var installDir = GetInstallDir();
        if (installDir == null) return null;
        return Path.Combine(installDir, ProfileDirName, ProfileFileName);
    }

    /// <summary>
    /// Generates the full RTSS profile content for exefile.exe.
    /// Uses IdleLimitTime (microseconds) = 1,000,000 / targetFPS for background limiting.
    /// Profile format matches the AHK pre-release exactly.
    /// </summary>
    public static string GenerateProfileContent(int fpsLimit, int activeFps = 0, int delayMs = 250)
    {
        if (fpsLimit < 1 || fpsLimit > 240) throw new ArgumentOutOfRangeException(nameof(fpsLimit));
        if (activeFps < 0 || activeFps > 1000) throw new ArgumentOutOfRangeException(nameof(activeFps));
        if (delayMs < 0 || delayMs > 10000) throw new ArgumentOutOfRangeException(nameof(delayMs));
        // RTSS uses IdleLimitTime in microseconds: 1,000,000 / targetFPS
        long idleTime = (long)Math.Round(1_000_000.0 / fpsLimit);
        string timestamp = DateTime.Now.ToString("dd-MM-yyyy, HH:mm:ss");

        return
            "[OSD]\n" +
            "EnableOSD=0\n" +
            "EnableBgnd=1\n" +
            "EnableFill=1\n" +
            "EnableStat=0\n" +
            "BaseColor=00FF8000\n" +
            "BgndColor=00000000\n" +
            "FillColor=80000000\n" +
            "PositionX=1\n" +
            "PositionY=1\n" +
            "ZoomRatio=2\n" +
            "CoordinateSpace=0\n" +
            "EnableFrameColorBar=0\n" +
            "FrameColorBarMode=0\n" +
            "RefreshPeriod=500\n" +
            "IntegerFramerate=1\n" +
            "MaximumFrametime=0\n" +
            "EnableFrametimeHistory=0\n" +
            "FrametimeHistoryWidth=-32\n" +
            "FrametimeHistoryHeight=-4\n" +
            "FrametimeHistoryStyle=0\n" +
            "ScaleToFit=0\n" +
            "[Statistics]\n" +
            "FramerateAveragingInterval=1000\n" +
            "PeakFramerateCalc=0\n" +
            "PercentileCalc=0\n" +
            "FrametimeCalc=0\n" +
            "PercentileBuffer=0\n" +
            "[Framerate]\n" +
            $"Limit={activeFps}\n" +
            "LimitDenominator=1\n" +
            "LimitTime=0\n" +
            "LimitTimeDenominator=1\n" +
            "SyncDisplay=0\n" +
            "SyncScanline0=0\n" +
            "SyncScanline1=0\n" +
            "SyncPeriods=0\n" +
            "SyncLimiter=0\n" +
            "PassiveWait=1\n" +
            "ReflexSleep=0\n" +
            "ReflexSetLatencyMarker=1\n" +
            "EnableIdleMode=1\n" +
            $"IdleModeDetectionDelay={delayMs}\n" +
            $"IdleLimitTime={idleTime}\n" +
            "[Hooking]\n" +
            "EnableHooking=1\n" +
            "EnableFloatingInjectionAddress=0\n" +
            "EnableDynamicOffsetDetection=0\n" +
            "HookLoadLibrary=0\n" +
            "HookDirectDraw=1\n" +
            "HookDirect3D8=1\n" +
            "HookDirect3D9=1\n" +
            "HookDirect3DSwapChain9Present=1\n" +
            "HookDXGI=1\n" +
            "HookDirect3D12=1\n" +
            "HookOpenGL=1\n" +
            "HookVulkan=1\n" +
            "InjectionDelay=15000\n" +
            "UseDetours=0\n" +
            "[Font]\n" +
            "Height=-9\n" +
            "Weight=400\n" +
            "Face=Unispace\n" +
            "Load=\n" +
            "[RendererDirect3D8]\n" +
            "Implementation=2\n" +
            "[RendererDirect3D9]\n" +
            "Implementation=2\n" +
            "[RendererDirect3D10]\n" +
            "Implementation=2\n" +
            "[RendererDirect3D11]\n" +
            "Implementation=2\n" +
            "[RendererDirect3D12]\n" +
            "Implementation=2\n" +
            "[RendererOpenGL]\n" +
            "Implementation=2\n" +
            "[RendererVulkan]\n" +
            "Implementation=2\n" +
            "[Info]\n" +
            $"Timestamp={timestamp}\n";
    }

    /// <summary>
    /// Restarts RTSS so it picks up the new profile.
    /// Uses elevated ShellExecute to taskkill and relaunch since RTSS runs elevated.
    /// </summary>
    public static void RestartRtss()
    {
        var installDir = GetInstallDir();
        if (installDir == null) return;

        var rtssExe = Path.Combine(installDir, "RTSS.exe");
        bool isRunning = Process.GetProcessesByName("RTSS").Length > 0;

        if (isRunning)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c taskkill /IM RTSS.exe /F & timeout /t 1 /nobreak >nul & start \"\" \"{rtssExe}\"",
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true
                };
                var proc = Process.Start(psi);
                proc?.WaitForExit(5000);
                Debug.WriteLine("[RTSS:Restart] ✅ RTSS restarted");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                Debug.WriteLine("[RTSS:Restart] ⚠ User cancelled UAC for restart");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[RTSS:Restart] ❌ Error: {ex.Message}");
            }
        }
        else
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = rtssExe, UseShellExecute = true });
                Debug.WriteLine("[RTSS:Restart] ✅ RTSS launched");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[RTSS:Restart] ❌ Could not start RTSS: {ex.Message}");
            }
        }
    }

    // Only change the limiter keys; keep user OSD, hooking and renderer settings.
    internal static string MergeLimiterSettings(string existing, int fpsLimit, int activeFps, int delayMs)
    {
        var generated = GenerateProfileContent(fpsLimit, activeFps, delayMs);
        if (string.IsNullOrWhiteSpace(existing)) return generated;
        var keys = new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Limit"] = activeFps.ToString(),
            ["LimitDenominator"] = "1",
            ["LimitTime"] = "0",
            ["LimitTimeDenominator"] = "1",
            ["EnableIdleMode"] = "1",
            ["IdleModeDetectionDelay"] = delayMs.ToString(),
            ["IdleLimitTime"] = ((long)Math.Round(1000000.0 / fpsLimit)).ToString()
        };
        var result = new System.Collections.Generic.List<string>();
        bool section = false, found = false;
        void Flush()
        {
            foreach (var pair in keys) result.Add(pair.Key + "=" + pair.Value);
        }
        foreach (var line in existing.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("["))
            {
                if (section) Flush();
                section = trimmed.Equals("[Framerate]", StringComparison.OrdinalIgnoreCase);
                found |= section;
            }
            if (section && trimmed.Contains("=") && keys.ContainsKey(trimmed.Split('=')[0].Trim())) continue;
            result.Add(line);
        }
        if (section) Flush();
        if (!found) { result.Add("[Framerate]"); Flush(); }
        return string.Join("\r\n", result);
    }

    internal static bool ProfileMatches(string profile, int fpsLimit, int activeFps, int delayMs)
    {
        var expected = new System.Collections.Generic.Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Limit"] = activeFps.ToString(), ["LimitDenominator"] = "1",
            ["LimitTime"] = "0", ["LimitTimeDenominator"] = "1",
            ["EnableIdleMode"] = "1", ["IdleModeDetectionDelay"] = delayMs.ToString(),
            ["IdleLimitTime"] = ((long)Math.Round(1000000.0 / fpsLimit)).ToString()
        };
        bool section = false;
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in profile.Split('\n'))
        {
            var text = line.Trim();
            if (text.StartsWith("[")) { section = text.Equals("[Framerate]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!section) continue;
            int eq = text.IndexOf('=');
            if (eq < 0) continue;
            var key = text.Substring(0, eq).Trim();
            if (expected.TryGetValue(key, out var value) &&
                (!seen.Add(key) || text.Substring(eq + 1).Trim() != value)) return false;
        }
        return seen.Count == expected.Count;
    }

    public static (bool success, string message) GenerateProfile(int fpsLimit, int activeFps = 0, int delayMs = 250)
    {
        var dir = GetInstallDir();
        if (dir == null || !File.Exists(Path.Combine(dir, "RTSS.exe")))
            return (false, "RTSS not installed.");
        if (Process.GetProcessesByName("exefile").Length > 0)
            return (false, "Close all EVE clients before applying the RTSS profile, then reopen them.");
        string profile = Path.Combine(dir, ProfileDirName, ProfileFileName);
        string temp = Path.Combine(Path.GetTempPath(), "ecc-rtss-" + Guid.NewGuid().ToString("N"));
        bool wasRunning = Process.GetProcessesByName("RTSS").Length > 0;
        try
        {
            Directory.CreateDirectory(temp);
            // Stop the server before reading or writing: it may flush its cached profile on exit.
            if (wasRunning)
            {
                using var stop = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                    Arguments = "/IM RTSS.exe /F",
                    UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
                });
                if (stop == null || !stop.WaitForExit(15000) || Process.GetProcessesByName("RTSS").Length > 0)
                    return (false, "RTSS could not be stopped. Exit it from the tray and retry.");
            }
            if (Process.GetProcessesByName("RTSS").Length > 0)
                return (false, "RTSS is still running. Exit it and retry.");
            var content = MergeLimiterSettings(File.Exists(profile) ? File.ReadAllText(profile) : "", fpsLimit, activeFps, delayMs);
            var source = Path.Combine(temp, "exefile.exe.cfg");
            File.WriteAllText(source, content, new System.Text.UTF8Encoding(false));
            // A unique backup avoids overwriting the original configuration.
            var backup = profile + "." + Guid.NewGuid().ToString("N") + ".bak";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(profile)!);
                if (File.Exists(profile)) File.Copy(profile, backup);
                File.Copy(source, profile, true);
            }
            catch (UnauthorizedAccessException)
            {
                // Use literal paths in the elevated copy operation.
                string Q(string value) => "'" + value.Replace("'", "''") + "'";
                string script = "$ErrorActionPreference='Stop'; " +
                    "New-Item -ItemType Directory -Force -Path " + Q(Path.GetDirectoryName(profile)!) + " | Out-Null; " +
                    "if (Test-Path -LiteralPath " + Q(profile) + ") { Copy-Item -LiteralPath " + Q(profile) + " -Destination " + Q(backup) + " -ErrorAction Stop }; " +
                    "Copy-Item -LiteralPath " + Q(source) + " -Destination " + Q(profile) + " -Force -ErrorAction Stop";
                string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
                using var copy = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                    Arguments = "-NoProfile -NonInteractive -EncodedCommand " + encoded,
                    Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden
                });
                if (copy == null || !copy.WaitForExit(30000) || copy.ExitCode != 0)
                    return (false, "Elevated profile copy failed or timed out.");
            }
            if (!ProfileMatches(File.ReadAllText(profile), fpsLimit, activeFps, delayMs))
                return (false, "Written profile does not match the requested settings.");
            if (Process.GetProcessesByName("RTSS").Length == 0)
                Process.Start(new ProcessStartInfo { FileName = Path.Combine(dir, "RTSS.exe"), WorkingDirectory = dir, UseShellExecute = true });
            System.Threading.Thread.Sleep(1500);
            if (Process.GetProcessesByName("RTSS").Length == 0)
                return (false, "Profile written, but RTSS did not start.");
            if (!ProfileMatches(File.ReadAllText(profile), fpsLimit, activeFps, delayMs))
                return (false, "RTSS changed the requested profile on startup. Run diagnostics.");
            return (true, "RTSS profile verified on disk after restart. Reopen EVE to verify live FPS. Backup: " + backup);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "Administrator permission declined. Profile application not verified.");
        }
        catch (Exception ex) { return (false, "RTSS profile application failed: " + ex.Message); }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
            if (wasRunning && Process.GetProcessesByName("RTSS").Length == 0)
                try { Process.Start(new ProcessStartInfo { FileName = Path.Combine(dir, "RTSS.exe"), WorkingDirectory = dir, UseShellExecute = true }); } catch { }
        }
    }
}
