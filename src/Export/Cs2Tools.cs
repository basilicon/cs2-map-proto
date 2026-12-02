using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Cs2MapProto.Export;

/// <summary>Locates CS2 Workshop Tools binaries from a .vmap path inside
/// ...\Counter-Strike Global Offensive\content\csgo_addons\&lt;addon&gt;\maps\ and runs them.</summary>
public static class Cs2Tools
{
    public static string FindBinDir(string vmapPath)
    {
        if (string.IsNullOrWhiteSpace(vmapPath)) return null;
        var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(vmapPath)) ?? "");
        while (dir != null)
        {
            var bin = Path.Combine(dir.FullName, "game", "bin", "win64");
            if (File.Exists(Path.Combine(bin, "resourcecompiler.exe"))) return bin;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>CS2 install folders ("...\Counter-Strike Global Offensive"): first the one above hintPath (an export
    /// target inside it), then those with the Workshop Tools, then the rest Steam knows about.</summary>
    public static System.Collections.Generic.List<string> FindInstallRoots(string hintPath = null)
    {
        var found = SteamLibraries()
            .Select(lib => Path.Combine(lib, "steamapps", "common", "Counter-Strike Global Offensive"))
            .Where(Directory.Exists)
            .OrderBy(r => File.Exists(Path.Combine(r, "game", "bin", "win64", "resourcecompiler.exe")) ? 0 : 1);
        var roots = new System.Collections.Generic.List<string>();
        var bin = FindBinDir(hintPath);
        if (bin != null) roots.Add(Path.GetFullPath(Path.Combine(bin, "..", "..", "..")));
        foreach (var r in found)
            if (!roots.Contains(r, StringComparer.OrdinalIgnoreCase)) roots.Add(r);
        return roots;
    }

    static System.Collections.Generic.List<string> SteamLibraries()
    {
        var libraries = new System.Collections.Generic.List<string>();
        foreach (var steam in SteamDirs())
        {
            var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            foreach (var line in File.ReadAllLines(vdf))
            {
                var parts = line.Trim().Split('"', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && parts[0] == "path") libraries.Add(parts[^1].Replace(@"\\", @"\"));
            }
        }
        return libraries.Distinct().ToList();
    }

    static string[] SteamDirs()
    {
        if (OperatingSystem.IsWindows()) return new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam" };
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS()) return new[] { Path.Combine(home, "Library", "Application Support", "Steam") };
        return new[]
        {
            Path.Combine(home, ".local", "share", "Steam"), Path.Combine(home, ".steam", "steam"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"), // Flatpak
            Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam"),
        };
    }

    /// <summary>content\csgo_addons of a CS2 install that has the Workshop Tools (found via Steam's library list),
    /// or null. Used as the default folder for the export dialog.</summary>
    public static string FindAddonsContentDir()
    {
        // Installs with the Workshop Tools come first.
        return FindInstallRoots().Select(r => Path.Combine(r, "content", "csgo_addons")).FirstOrDefault(Directory.Exists);
    }

    /// <summary>A Workshop Tools program, or null when there is none to run: they're Windows programs.</summary>
    public static string Tool(string vmapPath, string exe)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var bin = FindBinDir(vmapPath);
        return bin == null ? null : Path.Combine(bin, exe);
    }

    /// <summary>True when the path sits in content\csgo_addons\&lt;addon&gt;\maps, which the compiler requires.</summary>
    public static bool IsInAddon(string vmapPath, out string addon)
    {
        addon = null;
        var parts = Path.GetFullPath(vmapPath).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        int i = Array.FindIndex(parts, p => p.Equals("csgo_addons", StringComparison.OrdinalIgnoreCase));
        if (i < 1 || i + 2 >= parts.Length || !parts[i - 1].Equals("content", StringComparison.OrdinalIgnoreCase)) return false;
        addon = parts[i + 1];
        return parts.Skip(i + 2).First().Equals("maps", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compiles the map (world + physics; with bakeLighting also the lightmaps, which takes longer).
    /// Blocking; call off the main thread.</summary>
    public static (bool ok, string summary) Compile(string vmapPath, bool bakeLighting = false)
    {
        if (!OperatingSystem.IsWindows()) return (false, "Compiling needs CS2's Workshop Tools, which only run on Windows. The .vmap is written; compile it there.");
        var rc = Tool(vmapPath, "resourcecompiler.exe");
        if (rc == null) return (false, "resourcecompiler.exe not found above the .vmap path (is it inside CS2's content\\csgo_addons?)");
        if (!IsInAddon(vmapPath, out _)) return (false, "The .vmap must be in content\\csgo_addons\\<addon>\\maps to compile.");

        var psi = new ProcessStartInfo(rc)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(rc)!,
        };
        foreach (var a in new[] { "-i", Path.GetFullPath(vmapPath), "-world", "-phys", "-fshallow", "-nompi", "-nop4", "-unbufferedio", "-noassert" })
            psi.ArgumentList.Add(a);
        if (bakeLighting)
            foreach (var a in new[] { "-bakelighting", "-lightmapMaxResolution", "512", "-lightmapVRadQuality", "0" })
                psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10 * 60 * 1000)) { try { p.Kill(); } catch { } return (false, "resourcecompiler timed out"); }
        string log = stdout.Result + stderr.Result;
        File.WriteAllText(Path.ChangeExtension(vmapPath, ".compile.log"), log);
        var okLine = log.Split('\n').LastOrDefault(l => l.Contains(" compiled, ") && l.Contains(" failed"))?.Trim() ?? "";
        bool ok = p.ExitCode == 0 && okLine.Contains(" 0 failed");
        return (ok, ok ? $"Compiled: {okLine}  -> in CS2 (with Workshop Tools) run: map {Path.GetFileNameWithoutExtension(vmapPath)}"
                       : $"Compile failed ({okLine}); see {Path.ChangeExtension(vmapPath, ".compile.log")}");
    }
}
