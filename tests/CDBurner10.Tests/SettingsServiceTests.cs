using CDBurner10.Core.Settings;

namespace CDBurner10.Tests;

public sealed class SettingsServiceTests
{
    [Fact]
    public void Defaults_AndJsonPersistenceRoundTrip_WorkCorrectly()
    {
        using var tmp = new TempDirectory();
        var svc = new SettingsService(tmp.Path);

        Assert.False(svc.IsPortableMode);
        Assert.Equal(Path.Combine(tmp.Path, "settings.json"), svc.SettingsFilePath);

        // Verify key defaults on a fresh AppSettings instance (independent of any legacy UserSettings.ini on host)
        var defaults = new AppSettings();
        Assert.Equal("Default", defaults.Theme);
        Assert.Equal("Disc", defaults.DataLabel);
        Assert.True(defaults.DataBurnEject);
        Assert.True(defaults.AudioAutoCDText);
        Assert.True(defaults.ShowNotifications);
        Assert.True(defaults.ShowProgressNotifications);
        Assert.Equal(2, defaults.AudioPauseLength);
        Assert.Equal(ReplayGainMode.None, defaults.AudioReplayGain);
        Assert.False(defaults.TelemetryEnabled);
        Assert.False(defaults.TelemetryPromptShown);
        Assert.Equal(string.Empty, defaults.TelemetryAnonymousId);

        // ResetToDefaults initializes a clean settings.json in the isolated directory
        svc.ResetToDefaults();

        // Mutate & Save
        svc.Current.Theme = "Dark";
        svc.Current.AppLanguage = "en-US";
        svc.Current.DataLabel = "Archive_$year";
        svc.Current.DataBurnVerify = true;
        svc.Current.ShowNotifications = false;
        svc.Current.ShowProgressNotifications = false;
        svc.Current.AudioReplayGain = ReplayGainMode.Album;
        svc.Current.AudioCrossfadingDuration = 3.5;
        svc.Current.CopyReadRetries = 7;
        svc.Current.TelemetryEnabled = true;
        svc.Current.TelemetryPromptShown = true;
        svc.Current.TelemetryAnonymousId = "11111111-2222-3333-4444-555555555555";
        svc.Save();

        Assert.True(File.Exists(svc.SettingsFilePath));

        // Reload in a fresh instance
        var svc2 = new SettingsService(tmp.Path);
        var loaded = svc2.Load();
        Assert.Equal("Dark", loaded.Theme);
        Assert.Equal("en-US", loaded.AppLanguage);
        Assert.Equal("Archive_$year", loaded.DataLabel);
        Assert.True(loaded.DataBurnVerify);
        Assert.False(loaded.ShowNotifications);
        Assert.False(loaded.ShowProgressNotifications);
        Assert.Equal(ReplayGainMode.Album, loaded.AudioReplayGain);
        Assert.Equal(3.5, loaded.AudioCrossfadingDuration);
        Assert.Equal(7, loaded.CopyReadRetries);
        Assert.True(loaded.TelemetryEnabled);
        Assert.True(loaded.TelemetryPromptShown);
        Assert.Equal("11111111-2222-3333-4444-555555555555", loaded.TelemetryAnonymousId);

        // ResetToDefaults
        svc2.ResetToDefaults();
        Assert.Equal("Default", svc2.Current.Theme);
        Assert.Equal("Disc", svc2.Current.DataLabel);
        Assert.False(svc2.Current.DataBurnVerify);
        Assert.True(svc2.Current.ShowNotifications);
        Assert.True(svc2.Current.ShowProgressNotifications);
        Assert.Equal(ReplayGainMode.None, svc2.Current.AudioReplayGain);
        Assert.False(svc2.Current.TelemetryEnabled);
        Assert.False(svc2.Current.TelemetryPromptShown);
        Assert.Equal(string.Empty, svc2.Current.TelemetryAnonymousId);
    }

    [Fact]
    public void LegacyJsonWithoutNotificationFlags_DefaultsNotificationFlagsToTrue()
    {
        using var tmp = new TempDirectory();
        var svc = new SettingsService(tmp.Path);
        File.WriteAllText(svc.SettingsFilePath, """{"DataLabel":"LegacyDisc"}""");

        var loaded = svc.Load();

        Assert.Equal("LegacyDisc", loaded.DataLabel);
        Assert.Equal("Default", loaded.Theme);
        Assert.True(loaded.ShowNotifications);
        Assert.True(loaded.ShowProgressNotifications);
        Assert.False(loaded.TelemetryEnabled);
        Assert.False(loaded.TelemetryPromptShown);
        Assert.Equal(string.Empty, loaded.TelemetryAnonymousId);
    }

    [Fact]
    public void PortableModeDetection_DetectsPortableFlagFile()
    {
        var flagPath = Path.Combine(AppContext.BaseDirectory, "portable.flag");
        bool existedBefore = File.Exists(flagPath);
        try
        {
            if (existedBefore) File.Delete(flagPath);
            var nonPortable = new SettingsService();
            Assert.False(nonPortable.IsPortableMode);

            File.WriteAllText(flagPath, "1");
            var portable = new SettingsService();
            Assert.True(portable.IsPortableMode);
            Assert.Equal(AppContext.BaseDirectory, portable.SettingsDirectory);
        }
        finally
        {
            if (!existedBefore && File.Exists(flagPath))
            {
                File.Delete(flagPath);
            }
        }
    }

    [Fact]
    public void ImportLegacyIni_ParsesAllSectionsAccurately()
    {
        using var tmp = new TempDirectory();
        var iniContent = """
            ; Legacy CDBurnerXP UserSettings.ini
            [General]
            AppLanguage=de-DE
            ExitToNotify=1
            LoggingEnabled=1
            LoggingLevel=3

            [Data]
            DataLabel=MyBackup
            DataBurnVerify=1
            DataBurnFinalize=true
            DataBurnEject=0
            CopyReadRetries=5
            DataFileSystemType=1
            DataUdfVersion=2

            [Iso]
            IsoEjectDisc=false
            IsoFinalize=1
            LastUsedIsoPath=D:\Images\boot.iso

            [Audio]
            AudioAutoCDText=0
            AudioReplayGain=2
            AudioPauseLength=4
            AudioBurnGapless=1
            AudioCrossfadingDuration=2.5
            CDTextEnabled=true
            """;

        var iniPath = tmp.CreateTextFile("UserSettings.ini", iniContent);
        var imported = SettingsService.ImportLegacyIni(iniPath);

        Assert.Equal("de-DE", imported.AppLanguage);
        Assert.True(imported.ExitToNotify);
        Assert.True(imported.LoggingEnabled);
        Assert.Equal(3, imported.LoggingLevel);

        Assert.Equal("MyBackup", imported.DataLabel);
        Assert.True(imported.DataBurnVerify);
        Assert.True(imported.DataBurnFinalize);
        Assert.False(imported.DataBurnEject);
        Assert.Equal(5, imported.CopyReadRetries);
        Assert.Equal(1, imported.DataFileSystemType);
        Assert.Equal(2, imported.DataUdfVersion);

        Assert.False(imported.IsoEjectDisc);
        Assert.True(imported.IsoFinalize);
        Assert.Equal(@"D:\Images\boot.iso", imported.LastUsedIsoPath);

        Assert.False(imported.AudioAutoCDText);
        Assert.Equal(ReplayGainMode.Album, imported.AudioReplayGain);
        Assert.Equal(4, imported.AudioPauseLength);
        Assert.True(imported.AudioBurnGapless);
        Assert.Equal(2.5, imported.AudioCrossfadingDuration);
        Assert.True(imported.CDTextEnabled);
        Assert.False(imported.TelemetryEnabled);
        Assert.False(imported.TelemetryPromptShown);
        Assert.Equal(string.Empty, imported.TelemetryAnonymousId);
    }
}
