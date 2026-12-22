using System.IO;

namespace NReader.Tests;

public class SettingsTests
{
    [Fact]
    public void A_hand_edited_file_is_brought_back_into_range()
    {
        File.WriteAllText(AppPaths.SettingsFile, """{ "RetentionDays": 0, "MaxEntries": 7 }""");
        try
        {
            var settings = Settings.Load();
            Assert.Equal(1, settings.RetentionDays);
            Assert.Equal(50, settings.MaxEntries);
        }
        finally { File.Delete(AppPaths.SettingsFile); }
    }

    [Fact]
    public void The_same_app_listed_twice_in_different_case_is_not_an_error()
    {
        File.WriteAllText(AppPaths.SettingsFile, """{ "MutedApps": { "App.One": "One", "app.one": "one again", "App.Two": null } }""");
        try
        {
            var settings = Settings.Load();
            Assert.Equal(2, settings.MutedApps.Count);
            Assert.True(settings.MutedApps.ContainsKey("APP.ONE"));
            Assert.Equal("", settings.MutedApps["app.two"]);
        }
        finally { File.Delete(AppPaths.SettingsFile); }
    }

    [Fact]
    public void A_file_that_is_not_valid_falls_back_to_the_defaults()
    {
        File.WriteAllText(AppPaths.SettingsFile, "{ not json");
        try
        {
            var settings = Settings.Load();
            Assert.Equal(30, settings.RetentionDays);
            Assert.Equal(5000, settings.MaxEntries);
            Assert.Empty(settings.MutedApps);
        }
        finally { File.Delete(AppPaths.SettingsFile); }
    }
}
