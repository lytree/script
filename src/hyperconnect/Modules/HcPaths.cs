using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32;
using Spectre.Console;
// ============================ 安装/数据目录探测 ============================

sealed record Install(string Version, string Root, string Exe)
{
    public string NativeHost => Path.Combine(Root, "resources", "native-interconnect", "win32", "MiPcContinuity.exe");
    public string ShellExt => Path.Combine(Root, "resources", "native-interconnect", "win32", "MiDropShellExt.dll");
    public string AsarUnpacked => Path.Combine(Root, "resources", "app.asar.unpacked");
}

sealed record AppData(string Root)
{
    public string Logs => Path.Combine(Root, "logs");
    public string MainLog => Path.Combine(Logs, "main.log");
    public string TransferLog => Path.Combine(Logs, "interconnect-transfer.log");
    public string PortFile => Path.Combine(Root, "windows-file-transfer-port.json");
    public string DeviceHistory => Path.Combine(Root, "interconnect", "device-history.json");
}

static class HcPaths
{
    static readonly string[] Roots =
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MI", "HyperConnect"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "MI", "HyperConnect"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MI", "HyperConnect"),
    };

    public static Install? Resolve(string? explicitExe)
    {
        if (!string.IsNullOrWhiteSpace(explicitExe))
        {
            var full = Path.GetFullPath(explicitExe!);
            if (!File.Exists(full)) return null;
            var root = Path.GetDirectoryName(full)!;
            return new Install(Path.GetFileName(root), root, full);
        }

        var env = Environment.GetEnvironmentVariable("HYPERCONNECT_HOME");
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env!);
        candidates.AddRange(UninstallLocations());
        foreach (var r in Roots)
        {
            if (string.IsNullOrWhiteSpace(r) || !Directory.Exists(r)) continue;
            candidates.AddRange(Directory.GetDirectories(r).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase));
            if (File.Exists(Path.Combine(r, "hyperConnect.exe"))) candidates.Add(r); // 无版本子目录的扁平安装
        }

        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var exe = Path.Combine(dir!, "hyperConnect.exe");
            if (File.Exists(exe)) return new Install(Path.GetFileName(dir!.TrimEnd('\\')), dir!, exe);
        }
        return null;
    }

    // 卸载项里拿 InstallLocation（覆盖自定义安装路径）
    static IEnumerable<string> UninstallLocations()
    {
        var found = new List<string>();
        if (!OperatingSystem.IsWindows()) return found;
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                     (RegistryHive.CurrentUser, RegistryView.Registry64),
                 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var un = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (un is null) continue;
                foreach (var name in un.GetSubKeyNames())
                {
                    using var sub = un.OpenSubKey(name);
                    var dn = sub?.GetValue("DisplayName") as string;
                    if (dn is null) continue;
                    if (!dn.Contains("小米互联", StringComparison.Ordinal) && !dn.Contains("HyperConnect", StringComparison.OrdinalIgnoreCase)) continue;
                    if (sub?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                        found.Add(loc);
                }
            }
            catch { /* 权限/视图问题直接跳过 */ }
        }
        return found;
    }

    // 小米电脑管家接管标记：存在即代表 HyperConnect 会主动禁用互联 UI
    public static string? PcManagerConflict()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\MI\HyperConnect\InterconnectConflict");
            if (k is null) return null;
            var v = k.GetValue("XiaomiPCManager");
            return v is null ? null : $@"HKLM\SOFTWARE\MI\HyperConnect\InterconnectConflict\XiaomiPCManager = {v}";
        }
        catch { return null; }
    }

    public static AppData? ResolveAppData()
    {
        var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MI", "ContinuityApp");
        return Directory.Exists(p) ? new AppData(p) : null;
    }
}

