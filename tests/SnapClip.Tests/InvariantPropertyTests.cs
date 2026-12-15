using SnapClip.Core.Logic;
using SnapClip.Core.Models;
using SnapClip.Core.Storage;
using Xunit;

namespace SnapClip.Tests;

public sealed class InvariantPropertyTests
{
    [Fact]
    public void Shortcuts_DefaultsConflictsAndReservedProtection()
    {
        Assert.Equal("Alt+1", ShortcutSpec.DefaultScreenshot.DisplayString);
        Assert.Equal("Alt+2", ShortcutSpec.DefaultRecording.DisplayString);
        Assert.Equal("Ctrl+1", ShortcutSpec.DefaultClipboard.DisplayString);

        Assert.Equal(HotkeyKind.Screenshot, ShortcutSpec.ConflictsWithGlobalShortcut(
            ShortcutSpec.DefaultScreenshot,
            ShortcutSpec.DefaultScreenshot,
            ShortcutSpec.DefaultRecording,
            ShortcutSpec.DefaultClipboard,
            ShortcutSpec.DefaultPhraseAlt));

        Assert.Equal(HotkeyKind.ScreenRecording, ShortcutSpec.ConflictsWithGlobalShortcut(
            ShortcutSpec.DefaultRecording,
            ShortcutSpec.DefaultScreenshot,
            ShortcutSpec.DefaultRecording,
            ShortcutSpec.DefaultClipboard,
            ShortcutSpec.DefaultPhraseAlt));

        // 防止 Ctrl+V / Ctrl+C / Alt+F4 劫持系统基础编辑或造成 Ctrl+V 递归自触发
        Assert.True(ShortcutSpec.IsReservedSystemShortcut(new ShortcutSpec(0x56, KeyModifiers.Control))); // Ctrl+V
        Assert.True(ShortcutSpec.IsReservedSystemShortcut(new ShortcutSpec(0x43, KeyModifiers.Control))); // Ctrl+C
        Assert.True(ShortcutSpec.IsReservedSystemShortcut(new ShortcutSpec(0x73, KeyModifiers.Alt)));     // Alt+F4
        Assert.False(ShortcutSpec.IsReservedSystemShortcut(new ShortcutSpec(0x45, KeyModifiers.Alt)));    // Alt+E
        Assert.False(ShortcutSpec.IsReservedSystemShortcut(new ShortcutSpec(0x56, KeyModifiers.Control | KeyModifiers.Shift))); // Ctrl+Shift+V
    }

    [Fact]
    public void DoubleTapDetector_CleanDoubleTapFiresAndComboNeverFalseFires()
    {
        var det = new DoubleTapDetector();
        Assert.False(det.Feed(false, KeyModifiers.Alt, KeyModifiers.Alt, 1.00));
        Assert.False(det.Feed(false, KeyModifiers.None, KeyModifiers.Alt, 1.08));
        Assert.False(det.Feed(false, KeyModifiers.Alt, KeyModifiers.Alt, 1.18));
        Assert.True(det.Feed(false, KeyModifiers.None, KeyModifiers.Alt, 1.24));

        // Alt+1 组合键必须污染并作废本次修饰键点击，绝不误触双击 Alt
        det.Reset();
        Assert.False(det.Feed(false, KeyModifiers.Alt, KeyModifiers.Alt, 2.00));
        Assert.False(det.Feed(true, KeyModifiers.Alt, KeyModifiers.Alt, 2.04)); // 按下主键 1
        Assert.False(det.Feed(false, KeyModifiers.None, KeyModifiers.Alt, 2.10));
        Assert.False(det.Feed(false, KeyModifiers.Alt, KeyModifiers.Alt, 2.20));
        Assert.False(det.Feed(false, KeyModifiers.None, KeyModifiers.Alt, 2.26));
    }

    [Fact]
    public void ClipboardClassifier_PromotesSingleWeChatImageFileToImage()
    {
        Assert.Equal(ClipboardItemKind.Image, ClipboardClassifier.Classify(false, new[] { @"C:\Users\me\WeChat Files\a1b2c3.jpg" }, null));
        Assert.Equal(ClipboardItemKind.Image, ClipboardClassifier.Classify(false, new[] { @"C:\tmp\photo.webp" }, null));
        Assert.Equal(ClipboardItemKind.File, ClipboardClassifier.Classify(false, new[] { @"C:\tmp\a.jpg", @"C:\tmp\b.jpg" }, null));
        Assert.Equal(ClipboardItemKind.File, ClipboardClassifier.Classify(false, new[] { @"C:\tmp\doc.pdf" }, null));
        Assert.Equal(ClipboardItemKind.Link, ClipboardClassifier.Classify(false, null, "https://example.com/path"));
        Assert.Equal(ClipboardItemKind.Text, ClipboardClassifier.Classify(false, null, "普通文本"));
    }

    [Fact]
    public void PhraseRepository_PersistenceShortcutUniquenessAndBackupRoundTrip()
    {
        var dir1 = Path.Combine(Path.GetTempPath(), $"snapclip_test_{Guid.NewGuid():N}");
        var dir2 = Path.Combine(Path.GetTempPath(), $"snapclip_test_{Guid.NewGuid():N}");
        try
        {
            using var store1 = new SQLiteStore(dir1);
            var repo1 = new PhraseRepository(store1);
            var g = repo1.AddGroup("工作");
            var altE = new ShortcutSpec(0x45, KeyModifiers.Alt);
            var ctrlAltQ = new ShortcutSpec(0x51, KeyModifiers.Control | KeyModifiers.Alt);

            var p1 = repo1.AddPhrase(g.Id, "邮箱", "me@example.com", altE);
            Assert.NotNull(p1);
            Assert.Equal(altE, p1!.Shortcut);

            // 新短语绑定同一个 Alt+E，自动从旧短语解绑，保持全局唯一
            var p2 = repo1.AddPhrase(g.Id, "模板", "今天 {date} 内容：\n{clipboard}", altE);
            Assert.NotNull(p2);
            Assert.Null(repo1.Items.First(x => x.Id == p1.Id).Shortcut);
            Assert.Equal(altE, repo1.Items.First(x => x.Id == p2!.Id).Shortcut);

            repo1.UpdatePhraseShortcut(p1.Id, ctrlAltQ);
            var json = repo1.ExportBackupJson();

            using var store2 = new SQLiteStore(dir2);
            var repo2 = new PhraseRepository(store2);
            var (gAdded, pAdded) = repo2.ImportBackupJson(json);
            Assert.Equal(1, gAdded);
            Assert.Equal(2, pAdded);
            Assert.Equal(ctrlAltQ, repo2.Items.First(x => x.Title == "邮箱").Shortcut);
            Assert.Equal(altE, repo2.Items.First(x => x.Title == "模板").Shortcut);

            // 动态模板变量展开
            var expanded = PhraseTemplateExpander.Expand(
                "今天 {date} {time} ({weekday})：{clipboard}",
                "测试文本",
                new DateTime(2026, 12, 15, 16, 30, 0));
            Assert.Equal("今天 2026-12-15 16:30 (星期二)：测试文本", expanded);
        }
        finally
        {
            try { Directory.Delete(dir1, true); } catch { }
            try { Directory.Delete(dir2, true); } catch { }
        }
    }

    [Fact]
    public void ScreenRecording_EvenEncoderPixelsTargetPriorityAndTrimClamping()
    {
        // 1. 偶数像素编码对齐与各画质上限不变量
        int[] oddSizes = { 19, 333, 1365, 1921, 2561, 3840 };
        foreach (var q in Enum.GetValues<RecordingQuality>())
        {
            foreach (var w in oddSizes)
            {
                foreach (var h in new[] { 27, 769, 1081, 2160 })
                {
                    var (ew, eh) = RecordingGeometry.ComputeEncoderPixelSize(w, h, q);
                    Assert.Equal(0, ew % 2);
                    Assert.Equal(0, eh % 2);
                    Assert.True(ew >= 64 && eh >= 64);
                    Assert.True(Math.Max(ew, eh) <= q.MaxPixelLongEdge());
                    Assert.True(q.TargetBitrateBps(ew, eh) >= 500_000);
                }
            }
        }

        // 2. 自动识窗 / 空白处默认全屏 / 框选区域 / 强制全屏 优先级不变量
        var monitor = new PixelRect(0, 0, 1920, 1080);
        var win = new WindowRectInfo(101, "Chrome", "Browser", new PixelRect(120, 80, 1200, 720));
        var region = new PixelRect(300, 200, 640, 360);

        var emptyTarget = RecordingGeometry.ResolveStartTarget(@"\\.\DISPLAY1", monitor, null, null, null, false);
        Assert.Equal(RecordingTargetKind.FullScreen, emptyTarget.Kind);
        Assert.Equal(new PixelRect(0, 0, 1920, 1080), emptyTarget.LocalCaptureRectPx);

        var hoverTarget = RecordingGeometry.ResolveStartTarget(@"\\.\DISPLAY1", monitor, null, null, win, false);
        Assert.Equal(RecordingTargetKind.Window, hoverTarget.Kind);
        Assert.Equal(win.BoundsPx, hoverTarget.GlobalCaptureRectPx);

        var regionTarget = RecordingGeometry.ResolveStartTarget(@"\\.\DISPLAY1", monitor, region, null, win, false);
        Assert.Equal(RecordingTargetKind.Region, regionTarget.Kind);
        Assert.Equal(region, regionTarget.GlobalCaptureRectPx);

        var forcedFull = RecordingGeometry.ResolveStartTarget(@"\\.\DISPLAY1", monitor, region, win, win, true);
        Assert.Equal(RecordingTargetKind.FullScreen, forcedFull.Kind);

        // 3. 首尾裁切区间钳制不变量
        var r1 = VideoTrimRange.Clamped(-10, 999, 15.0);
        Assert.Equal(0, r1.Start);
        Assert.Equal(15.0, r1.End);
        Assert.False(r1.IsTrimmed(15.0));

        var r2 = VideoTrimRange.Clamped(10.0, 2.0, 15.0);
        Assert.True(r2.Duration >= VideoTrimRange.MinSpan - 0.001);
        Assert.True(r2.End <= 15.0);
        Assert.True(r2.IsTrimmed(15.0));
    }
}
