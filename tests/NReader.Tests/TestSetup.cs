using System.IO;
using System.Runtime.CompilerServices;

namespace NReader.Tests;

/// <summary>
/// Points the program's data folder at a throwaway one for the whole test run, so that nothing
/// here can read, change or write to a real saved history or the real log.
/// </summary>
internal static class TestSetup
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "nreader-tests-" + Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Start()
    {
        Directory.CreateDirectory(Root);
        AppPaths.DataDir = Root;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        };
    }

    /// <summary>A fresh, empty folder for one test.</summary>
    public static string NewFolder()
    {
        string folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
