using System.ComponentModel;
using System.Diagnostics;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Open Log (Settings and the window's ⋯ menu): Explorer is asked once, a missing file is made (never an existing
/// one emptied), and a failure gives a short reason (also logged) where it used to be silent. Temporary folders; Explorer
/// is a stand-in that records what it was asked and never starts anything.</summary>
public sealed class OpenLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jbtt-openlog-" + Guid.NewGuid().ToString("N"));
    private readonly List<LogFile> _made = new();
    private readonly List<ProcessStartInfo> _asked = new();

    private LogFile Make(string dir, Exception? shellRefuses = null)
    {
        var log = new LogFile(dir) { StartShell = psi => { _asked.Add(psi); if (shellRefuses != null) throw shellRefuses; } };
        _made.Add(log);
        return log;
    }

    public void Dispose()
    {
        foreach (var l in _made) l.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void AnExistingLogIsShownOnceAndKept()
    {
        var log = Make(Path.Combine(_root, "logs"));
        log.Write("placeholder line one");
        log.Flush();
        Assert.Null(log.TryOpen());
        var psi = Assert.Single(_asked);
        Assert.Equal("explorer.exe", psi.FileName);
        Assert.Equal($"/select,\"{log.FilePath}\"", psi.Arguments);
        Assert.Contains("placeholder line one", File.ReadAllText(log.FilePath));
    }

    [Fact]
    public void AMissingFolderAndFileAreMadeFirst()
    {
        var dir = Path.Combine(_root, "logs");
        var log = Make(dir);
        Directory.Delete(dir, true);   // the folder went away after the start
        Assert.Null(log.TryOpen());
        Assert.True(File.Exists(log.FilePath));
        Assert.Single(_asked);
    }

    [Fact]
    public void AFolderThatCantBeMadeSaysSoAndAsksNothing()
    {
        Directory.CreateDirectory(_root);
        var blocked = Path.Combine(_root, "logs");
        File.WriteAllText(blocked, "placeholder: a file where the folder should be");
        var log = Make(blocked);
        var reason = log.TryOpen();
        Assert.Equal("the log folder isn't available", reason);
        Assert.Empty(_asked);
        Assert.Equal($"Couldn't open the log: the log folder isn't available. It's in {blocked}.",
                     LogFile.OpenFailedMessage(reason!, log.Folder));
    }

    [Fact]
    public void AFileThatCantBeMadeSaysSo()
    {
        var dir = Path.Combine(_root, "logs");
        var log = Make(dir);
        Directory.CreateDirectory(log.FilePath);   // a folder where the file should be: it can't be opened for writing
        Assert.NotNull(log.TryOpen());
        Assert.Empty(_asked);
    }

    [Fact]
    public void ExplorerRefusingSaysSoAndIsLogged()
    {
        var log = Make(Path.Combine(_root, "logs"), new Win32Exception(2, "placeholder: the system cannot find the file"));
        Assert.Equal("Windows couldn't start File Explorer", log.TryOpen());
        Assert.Single(_asked);
        log.Flush();
        Assert.Contains("Open Log failed: Windows couldn't start File Explorer (Win32Exception", File.ReadAllText(log.FilePath));
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException), LogFile.OpenStep.Folder, "Windows refused access to the log folder")]
    [InlineData(typeof(UnauthorizedAccessException), LogFile.OpenStep.File, "Windows refused access to the log folder")]
    [InlineData(typeof(IOException), LogFile.OpenStep.Folder, "the log folder isn't available")]
    [InlineData(typeof(DirectoryNotFoundException), LogFile.OpenStep.Folder, "the log folder isn't available")]
    [InlineData(typeof(IOException), LogFile.OpenStep.File, "the log file couldn't be created")]
    [InlineData(typeof(InvalidOperationException), LogFile.OpenStep.File, "something unexpected went wrong")]
    [InlineData(typeof(Win32Exception), LogFile.OpenStep.Shell, "Windows couldn't start File Explorer")]
    [InlineData(typeof(UnauthorizedAccessException), LogFile.OpenStep.Shell, "Windows couldn't start File Explorer")]
    public void TheReasonIsShort(Type exception, LogFile.OpenStep step, string reason) =>
        Assert.Equal(reason, LogFile.OpenFailureReason((Exception)Activator.CreateInstance(exception)!, step));

    [Fact]
    public void BothButtonsUseTheSameOffThreadOpenerWithAMessage()
    {
        string win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var settings = CSharpSource.Read(Path.Combine(win, "SettingsDialog.cs"));
        var form = CSharpSource.Read(Path.Combine(win, "MainForm.cs"));
        Assert.True(settings.Contains("_openLog.Click += (_, _) => OpenLogAction.Run(this, _openLog);"));
        Assert.True(form.Contains("menu.Items.Add(\"Open Log\", null, (_, _) => OpenLogAction.Run(this));"));
        Assert.False(settings.Contains("Log.Open()") || form.Contains("Log.Open()"), "no silent Open Log left");
        var action = CSharpSource.Read(Path.Combine(win, "OpenLogAction.cs"));
        Assert.True(action.Contains("await Task.Run(() => Log.TryOpen());"));
        Assert.True(action.Contains("HouseMessage.Show(parent, LogFile.OpenFailedMessage(reason, Log.Folder), \"Open Log\","));
        Assert.True(action.Contains("if (button != null) button.Enabled = false;"));
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
