// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using MediaBrowser.Common.Configuration;

namespace IntroSkipper.Helper;

/// <summary>
/// Guesses how the running Jellyfin server was installed. The data and config directories together
/// identify an install type; the cache and log directories are often moved on their own.
/// </summary>
internal static class InstallLayout
{
    /// <summary>
    /// Describes the running server's install, followed by the operating system it reports,
    /// which inside a container is the image's.
    /// </summary>
    /// <param name="paths">The server's application paths.</param>
    /// <returns>For example "Debian/Ubuntu package (Debian GNU/Linux 13 (trixie))".</returns>
    public static string DescribeCurrent(IApplicationPaths paths)
    {
        var install = Guess(
            paths.ProgramDataPath,
            paths.ConfigurationDirectoryPath,
            OperatingSystem.IsWindows() ? "Windows"
                : OperatingSystem.IsMacOS() ? "macOS"
                : OperatingSystem.IsLinux() ? "Linux"
                : OperatingSystem.IsFreeBSD() ? "FreeBSD"
                : "Unknown system",
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
                || Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") is not null
                || File.Exists("/.dockerenv")
                || File.Exists("/run/.containerenv"),
            Environment.GetEnvironmentVariable("WEBUI_PORTS") is not null,
            File.Exists("/etc/debian_version") ? "Debian"
                : File.Exists("/etc/alpine-release") ? "Alpine"
                : File.Exists("/etc/arch-release") ? "Arch"
                : null,
            UsesDefaultDirectories(paths.ProgramDataPath, paths.ConfigurationDirectoryPath));
        return $"{install} ({RuntimeInformation.OSDescription})";
    }

    /// <summary>
    /// Guesses the install type from the server's directories and environment.
    /// </summary>
    /// <param name="data">The server's data directory (JELLYFIN_DATA_DIR).</param>
    /// <param name="config">The server's config directory (JELLYFIN_CONFIG_DIR).</param>
    /// <param name="system">The operating system's name, for example "Windows", "macOS" or "Linux".</param>
    /// <param name="isContainer">Whether the server runs in a container.</param>
    /// <param name="hasWebUiPorts">Whether WEBUI_PORTS is set, which the hotio image does.</param>
    /// <param name="distribution">"Debian" (or derived from it), "Alpine", "Arch", or null for any other system.</param>
    /// <param name="usesDefaults">Whether the directories are the ones Jellyfin picks when none are set.</param>
    /// <returns>The name of the install type.</returns>
    internal static string Guess(string data, string config, string system, bool isContainer, bool hasWebUiPorts, string? distribution, bool usesDefaults)
    {
        // hotio uses the same directories as linuxserver.io, so its variable has to decide first.
        if (isContainer && hasWebUiPorts)
        {
            return "Docker, hotio image";
        }

        // No macOS layout is known, so its directories say nothing about the install.
        if (system == "macOS")
        {
            return system;
        }

        // The server keeps a trailing separator from its environment variables or arguments.
        data = Path.TrimEndingDirectorySeparator(data);
        config = Path.TrimEndingDirectorySeparator(config);

        if (system == "Windows")
        {
            return string.Equals(data, @"C:\ProgramData\Jellyfin\Server", StringComparison.OrdinalIgnoreCase)
                && string.Equals(config, @"C:\ProgramData\Jellyfin\Server\config", StringComparison.OrdinalIgnoreCase)
                    ? InContainer("Windows installer")
                    : WithDirectories();
        }

        return (data, config) switch
        {
            // Rebuilds such as nyanmisaka/jellyfin keep the official directories and variables.
            ("/config", "/config/config") when isContainer => "Docker, official image or a rebuild of it",
            ("/config/data", "/config") when isContainer => "Docker, linuxserver.io image",

            // binhex and clion007 share their directories but not their base image.
            ("/config/data", "/config/config") when isContainer && distribution == "Arch" => "Docker, binhex image",
            ("/config/data", "/config/config") when isContainer && distribution == "Alpine" => "Docker, clion007 image",

            // Packages for other distributions use the same directories.
            ("/var/lib/jellyfin", "/etc/jellyfin") => InContainer(distribution == "Debian" ? "Debian/Ubuntu package" : "Linux package"),
            _ => WithDirectories(),
        };

        string InContainer(string name) => isContainer ? name + " in a container" : name;

        string WithDirectories()
            => (isContainer ? "Container" : system) + (usesDefaults ? " with default directories" : " with custom directories");
    }

    // Mirrors StartupHelpers.CreateApplicationPaths in Jellyfin: the per-user folders a portable build
    // uses. Unix keeps the config in its own folder unless the data directory already has one.
    internal static bool UsesDefaultDirectories(string data, string config)
    {
        data = Path.TrimEndingDirectorySeparator(data);
        config = Path.TrimEndingDirectorySeparator(config);
        var defaultData = Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "jellyfin");
        var defaultUnixConfig = Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "jellyfin");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(data, defaultData, comparison)
            && (string.Equals(config, Path.Join(defaultData, "config"), comparison)
                || (!OperatingSystem.IsWindows() && config == defaultUnixConfig));
    }
}
