using System.Runtime.InteropServices;

namespace CDBurner10.Core.Utilities;

/// <summary>
/// Resolves tool launch switches and creates Windows Desktop shortcuts (.lnk) that open CDBurner10 directly on a specific tool.
/// </summary>
public static class DesktopShortcutHelper
{
    public static string GetLaunchArgumentForRoute(string routeTag)
    {
        string normalized = (routeTag ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "data" => "/od",
            "audio" => "/oa",
            "iso" => "/oi",
            "video" => "/ov",
            "copy" => "/oc",
            "mp4" => "/omp4",
            "erase" => "/oe",
            "finalize" => "/of",
            "isoeditor" => "/oie",
            _ => $"/tool:{normalized}"
        };
    }

    public static bool TryResolveRouteFromLaunchArg(string? arg, out string routeTag)
    {
        routeTag = string.Empty;
        if (string.IsNullOrWhiteSpace(arg))
            return false;

        string trimmed = arg.Trim();
        string lower = trimmed.ToLowerInvariant();

        switch (lower)
        {
            case "/od":
            case "/od+update":
                routeTag = "data";
                return true;
            case "/oa":
                routeTag = "audio";
                return true;
            case "/oi":
                routeTag = "iso";
                return true;
            case "/ov":
                routeTag = "video";
                return true;
            case "/oc":
                routeTag = "copy";
                return true;
            case "/omp4":
                routeTag = "mp4";
                return true;
            case "/oe":
                routeTag = "erase";
                return true;
            case "/of":
                routeTag = "finalize";
                return true;
            case "/oie":
            case "/isoeditor":
                routeTag = "isoeditor";
                return true;
        }

        const string slashPrefix = "/tool:";
        const string dashPrefix = "--tool=";
        if (lower.StartsWith(slashPrefix, StringComparison.Ordinal))
        {
            string candidate = lower[slashPrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                routeTag = candidate;
                return true;
            }
        }
        else if (lower.StartsWith(dashPrefix, StringComparison.Ordinal))
        {
            string candidate = lower[dashPrefix.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                routeTag = candidate;
                return true;
            }
        }

        return false;
    }

    public static string SanitizeShortcutName(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return "Tool";

        char[] invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(displayName.Trim().Select(ch => Array.IndexOf(invalid, ch) >= 0 ? '-' : ch).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "Tool" : cleaned;
    }

    public static string BuildDesktopShortcutPath(string toolDisplayName, string? desktopDirectory = null)
    {
        string desktop = string.IsNullOrWhiteSpace(desktopDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : desktopDirectory;

        string safeName = SanitizeShortcutName(toolDisplayName);
        return Path.Combine(desktop, $"CDBurner10 - {safeName}.lnk");
    }

    public static string CreateDesktopShortcutForTool(
        string routeTag,
        string toolDisplayName,
        string? executablePath = null,
        string? desktopDirectory = null)
    {
        string exePath = string.IsNullOrWhiteSpace(executablePath)
            ? (Environment.ProcessPath ?? throw new InvalidOperationException("Unable to determine CDBurner10 executable path."))
            : executablePath;

        string shortcutPath = BuildDesktopShortcutPath(toolDisplayName, desktopDirectory);
        string launchArg = GetLaunchArgumentForRoute(routeTag);
        string workingDir = Path.GetDirectoryName(exePath) ?? string.Empty;

        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
            throw new PlatformNotSupportedException("Windows Script Host Shell COM object is not available.");

        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)
                ?? throw new InvalidOperationException("Failed to create WScript.Shell instance.");
            dynamic dynShell = shell;
            shortcut = dynShell.CreateShortcut(shortcutPath);
            dynamic dynShortcut = shortcut;
            dynShortcut.TargetPath = exePath;
            dynShortcut.Arguments = launchArg;
            dynShortcut.WorkingDirectory = workingDir;
            dynShortcut.Description = $"Open {toolDisplayName} in CDBurner10";
            dynShortcut.IconLocation = $"{exePath},0";
            dynShortcut.Save();
            return shortcutPath;
        }
        finally
        {
            if (shortcut is not null && OperatingSystem.IsWindows())
                Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null && OperatingSystem.IsWindows())
                Marshal.FinalReleaseComObject(shell);
        }
    }
}
