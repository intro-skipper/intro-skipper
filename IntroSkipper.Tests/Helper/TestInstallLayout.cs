// SPDX-FileCopyrightText: 2026 Kilian von Pflugk
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using IntroSkipper.Helper;
using Xunit;

namespace IntroSkipper.Tests;

public sealed class TestInstallLayout
{
    [Theory]
    [InlineData("/config", "/config/config", "Linux", true, false, "Debian", false, "Docker, official image or a rebuild of it")]
    [InlineData("/config/", "/config/config/", "Linux", true, false, "Debian", false, "Docker, official image or a rebuild of it")]
    [InlineData("/config/data", "/config", "Linux", true, false, null, false, "Docker, linuxserver.io image")]
    [InlineData("/config/data", "/config", "Linux", true, true, null, false, "Docker, hotio image")]
    [InlineData("/config/data", "/config/config", "Linux", true, false, "Arch", false, "Docker, binhex image")]
    [InlineData("/config/data", "/config/config", "Linux", true, false, "Alpine", false, "Docker, clion007 image")]
    [InlineData("/config/data", "/config/config", "Linux", true, false, null, false, "Container with custom directories")]
    [InlineData("/var/lib/jellyfin", "/etc/jellyfin", "Linux", false, false, "Debian", false, "Debian/Ubuntu package")]
    [InlineData("/var/lib/jellyfin", "/etc/jellyfin", "Linux", false, false, null, false, "Linux package")]
    [InlineData("/var/lib/jellyfin", "/etc/jellyfin", "Linux", true, false, "Debian", false, "Debian/Ubuntu package in a container")]
    [InlineData(@"c:\programdata\jellyfin\server", @"C:\ProgramData\Jellyfin\Server\config", "Windows", false, false, null, false, "Windows installer")]
    [InlineData(@"D:\jf", @"D:\jf\config", "Windows", false, false, null, false, "Windows with custom directories")]
    [InlineData("/data", "/data/config", "Linux", true, false, "Debian", false, "Container with custom directories")]
    [InlineData("/home/a/.local/share/jellyfin", "/home/a/.config/jellyfin", "Linux", false, false, "Debian", true, "Linux with default directories")]
    [InlineData("/srv/jellyfin", "/srv/jellyfin/config", "Linux", false, false, "Debian", false, "Linux with custom directories")]
    [InlineData("/root/.local/share/jellyfin", "/root/.config/jellyfin", "Linux", true, false, "Debian", true, "Container with default directories")]
    [InlineData(@"C:\Users\a\AppData\Local\jellyfin", @"C:\Users\a\AppData\Local\jellyfin\config", "Windows", false, false, null, true, "Windows with default directories")]
    [InlineData("/Users/a/Library/Application Support/jellyfin", "/Users/a/Library/Application Support/jellyfin/config", "macOS", false, false, null, false, "macOS")]
    [InlineData("/var/db/jellyfin", "/var/db/jellyfin/config", "FreeBSD", false, false, null, false, "FreeBSD with custom directories")]
    [InlineData("/config", "/config/config", "Linux", false, false, "Debian", false, "Linux with custom directories")]
    [InlineData("/config/data", "/config", "Linux", false, false, null, false, "Linux with custom directories")]
    [InlineData("/config/data", "/config/config", "Linux", false, false, "Arch", false, "Linux with custom directories")]
    [InlineData("/config/data", "/config/config", "Linux", false, false, "Alpine", false, "Linux with custom directories")]
    [InlineData(@"D:\jf", @"D:\jf\config", "Windows", true, false, null, false, "Container with custom directories")]
    [InlineData(@"C:\ProgramData\Jellyfin\Server", @"C:\ProgramData\Jellyfin\Server\config", "Windows", true, false, null, false, "Windows installer in a container")]
    public void GuessesInstall(string data, string config, string system, bool isContainer, bool hasWebUiPorts, string? distribution, bool usesDefaults, string expected)
    {
        Assert.Equal(expected, InstallLayout.Guess(data, config, system, isContainer, hasWebUiPorts, distribution, usesDefaults));
    }

    [Fact]
    public void RecognisesDefaultDirectories()
    {
        var data = Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "jellyfin");
        var config = Path.Join(data, "config");

        Assert.True(InstallLayout.UsesDefaultDirectories(data, config));
        Assert.True(InstallLayout.UsesDefaultDirectories(data + Path.DirectorySeparatorChar, config + Path.DirectorySeparatorChar));
        Assert.False(InstallLayout.UsesDefaultDirectories(data + "2", config));
        Assert.Equal(OperatingSystem.IsWindows(), InstallLayout.UsesDefaultDirectories(data.ToUpperInvariant(), config));
    }
}
