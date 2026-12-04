using System.IO;
using System.Windows.Media.Imaging;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.Services;
using Microsoft.Toolkit.Uwp.Notifications;
using Xunit;

namespace FishZeta.Tests;

public sealed class NewPackagesTests
{
    [Fact]
    public void CliCommandService_ParsesSubcommandsOptionsAndLegacyRestoreAndWatchdogArgs()
    {
        Assert.Equal(CliMode.NormalGui, CliCommandService.Parse([]).Mode);
        Assert.Equal(CliMode.Restore, CliCommandService.Parse(["--restore"]).Mode);
        Assert.Equal(CliMode.Restore, CliCommandService.Parse(["restore"]).Mode);

        var wd = CliCommandService.Parse(["--watchdog", "4242", @"Local\TestEv"]);
        Assert.Equal(CliMode.Watchdog, wd.Mode);
        Assert.Equal(4242, wd.ParentPid);
        Assert.Equal(@"Local\TestEv", wd.GracefulEventName);

        foreach (var simple in new[] { "toggle", "show", "hide", "organize", "search", "rollup", "lock" })
        {
            var outcome = CliCommandService.Parse([simple]);
            Assert.Equal(CliMode.RemoteCommand, outcome.Mode);
            Assert.Equal(simple, outcome.RemoteCommand);
            Assert.Null(outcome.RemoteArg);
        }

        var backup = CliCommandService.Parse(["backup", "--name", "WorkLayout"]);
        Assert.Equal(CliMode.RemoteCommand, backup.Mode);
        Assert.Equal("backup", backup.RemoteCommand);
        Assert.Equal("WorkLayout", backup.RemoteArg);

        var export = CliCommandService.Parse(["export-diagnostics", "-o", @"C:\temp\diag.zip"]);
        Assert.Equal(CliMode.RemoteCommand, export.Mode);
        Assert.Equal("export-diagnostics", export.RemoteCommand);
        Assert.Equal(@"C:\temp\diag.zip", export.RemoteArg);

        var clearDisk = CliCommandService.Parse(["clear-cache", "--disk"]);
        Assert.Equal(CliMode.RemoteCommand, clearDisk.Mode);
        Assert.Equal("clear-cache", clearDisk.RemoteCommand);
        Assert.Equal("disk", clearDisk.RemoteArg);

        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var invalid = CliCommandService.Parse(["--unknown-flag"], outWriter, errWriter);
        Assert.Equal(CliMode.HelpOrError, invalid.Mode);
        Assert.NotEqual(0, invalid.ExitCode);
    }

    [Fact]
    public void SingleInstanceIpcService_RoundTripsCommandsOverNamedPipe()
    {
        var pipeName = $"FishZeta_TestPipe_{Guid.NewGuid():N}";
        using (var server = new SingleInstanceIpcService(pipeName))
        {
            server.StartServer(req => new IpcCommandResponse(true, $"ACK:{req.Command}:{req.Arg}"));
            Thread.Sleep(50);

            var resp1 = SingleInstanceIpcService.TrySendCommand("backup", "MySnap", pipeName);
            Assert.NotNull(resp1);
            Assert.True(resp1!.Ok);
            Assert.Equal("ACK:backup:MySnap", resp1.Message);

            var resp2 = SingleInstanceIpcService.TrySendCommand("toggle", null, pipeName);
            Assert.NotNull(resp2);
            Assert.True(resp2!.Ok);
            Assert.Equal("ACK:toggle:", resp2.Message);
        }

        var afterDispose = SingleInstanceIpcService.TrySendCommand("show", null, pipeName, timeoutMs: 120);
        Assert.Null(afterDispose);
    }

    [Fact]
    public void ToastNotificationService_ParseToastArguments_ExtractsActionAndArg()
    {
        var raw = new ToastArguments
        {
            { "action", "open_folder" },
            { "arg", @"C:\Logs\diag.zip" }
        }.ToString();

        var (actionId, actionArg) = ToastNotificationService.ParseToastArguments(raw);
        Assert.Equal("open_folder", actionId);
        Assert.Equal(@"C:\Logs\diag.zip", actionArg);

        var (actionOnly, nullArg) = ToastNotificationService.ParseToastArguments("action=restart_admin");
        Assert.Equal("restart_admin", actionOnly);
        Assert.Null(nullArg);

        Assert.Equal((null, null), ToastNotificationService.ParseToastArguments(null));
        Assert.Equal((null, null), ToastNotificationService.ParseToastArguments("   "));
    }

    [Fact]
    public void ConfigService_SaveIfChanged_UsesPooledWriterAndDeduplicatesUnchangedConfig()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"fishzeta_pooled_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new ConfigService(tempFile);
            var cfg = ConfigService.CreateDefaultConfig();

            Assert.True(svc.SaveIfChanged(cfg));
            var firstWrite = File.GetLastWriteTimeUtc(tempFile);

            Thread.Sleep(30);
            Assert.False(svc.SaveIfChanged(cfg));
            Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(tempFile));

            cfg.PauseInFullScreen = false;
            Assert.True(svc.SaveIfChanged(cfg));

            var reloaded = svc.Load();
            Assert.False(reloaded.PauseInFullScreen);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task ShellIconService_SpanOwnerPathExtractsJumboPngThumbnail()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fishzeta_jumbo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pngPath = Path.Combine(tempDir, "jumbo.png");
            using (var bmp = new System.Drawing.Bitmap(256, 256, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.Transparent);
                    using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(240, 56, 189, 248));
                    g.FillEllipse(brush, 16, 16, 224, 224);
                }
                bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
            }

            var ticks = File.GetLastWriteTimeUtc(pngPath).Ticks;
            var tcs = new TaskCompletionSource<System.Windows.Media.ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ShellIconService.QueueThumbnail(pngPath, preferJumbo: true, ticks, img => tcs.TrySetResult(img));

            var thumb = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(thumb);
            Assert.True(thumb!.IsFrozen);
            var bmpSrc = Assert.IsAssignableFrom<BitmapSource>(thumb);
            Assert.True(bmpSrc.PixelWidth > 0 && bmpSrc.PixelHeight > 0);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ExtensionRuleMatcher_StringPool_MatchesWithoutRegressions()
    {
        var matcher = new ExtensionRuleMatcher();
        var docRule = new AutoRuleModel { Extensions = ".pdf; .docx , .md", Enabled = true };
        var wildRule = new AutoRuleModel { Extensions = "*", Enabled = true };

        Assert.True(matcher.IsMatch(@"C:\Docs\Q4.PDF", isDirectory: false, docRule));
        Assert.True(matcher.IsMatch(@"C:\Docs\Spec.docx", isDirectory: false, docRule));
        Assert.False(matcher.IsMatch(@"C:\Docs\App.exe", isDirectory: false, docRule));
        Assert.False(matcher.IsMatch(@"C:\Docs\Folder", isDirectory: true, docRule));
        Assert.True(matcher.IsMatch(@"C:\Docs\Anything.xyz", isDirectory: false, wildRule));
    }
}
