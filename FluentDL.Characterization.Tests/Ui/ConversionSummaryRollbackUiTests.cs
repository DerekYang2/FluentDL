using System.Diagnostics;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FluentDL.Core.Sources;
using static FluentDL.Characterization.Tests.Ui.QueueWorkflowSteps;
using static FluentDL.Characterization.Tests.Ui.UiSteps;

namespace FluentDL.Characterization.Tests.Ui;

[TestClass]
[TestCategory("UI")]
[TestCategory("Workflow")]
[DoNotParallelize]
public class ConversionSummaryRollbackUiTests
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);

    [TestMethod]
    [Timeout(6 * 60 * 1000)]
    public void ConversionSummaryComparisonRollbackLastSummaryResizeConflictAndClearWorkEndToEnd()
    {
        RequireSandbox();
        if (Environment.UserName != "WDAGUtilityAccount")
            Assert.Inconclusive("Window resizing and queue workflow UI tests are restricted to Windows Sandbox.");

        using var settings = new CatalogWorkflowUiTests.Profile();
        var track0 = Fixtures.Tracks[0]; // Daft Punk, Get Lucky
        var track4 = Fixtures.Tracks[4]; // Avicii, Levels

        using (var dev = DevApp.Launch())
        {
            Find(dev, "SearchBox", TimeSpan.FromSeconds(60));
            Resize(dev, 1280, 820);
            QueueConversionUiTests.ClearQueue(dev);

            Step(dev, "rollback-split-initial", () =>
            {
                Navigate(dev, "Queue");
                var menuItem = OpenLastSummaryMenu(dev);
                Assert.AreEqual("No conversion summary", Text(menuItem));
                Assert.IsFalse(menuItem.IsEnabled, "Conversion summary must be disabled before any run.");
                CloseLastSummaryMenu(dev);
            });

            Step(dev, "rollback-add-tracks", () =>
            {
                AddLink(dev, SourceIds.Qobuz, $"https://open.qobuz.com/track/{track0.QobuzId}", album: false);
                AddLink(dev, SourceIds.Qobuz, $"https://open.qobuz.com/track/{track4.QobuzId}", album: false);
                var saved = WaitSaved(2);
                Assert.AreEqual(SourceIds.Qobuz, saved[0].Source);
                Assert.AreEqual(SourceIds.Qobuz, saved[1].Source);
            });

            Step(dev, "rollback-convert-and-live-resize", () =>
            {
                Navigate(dev, "Queue");
                QueueConversionUiTests.Convert(dev, ["Qobuz"], "Deezer");
                Find(dev, "SuccessTab").Patterns.SelectionItem.Pattern.Select();

                WaitUntil(() => FindAll(dev, cf => cf.ByAutomationId("ConversionComparisonRow")).Length == 2,
                    DefaultTimeout, "two comparison rows in the Success tab");
                Assert.AreEqual(0, FindAll(dev, cf => cf.ByAutomationId("CompactResultRow")).Length,
                    "Converted rows should use ConversionComparisonRow instead of CompactResultRow.");
                var buttons = FindAll(dev, cf => cf.ByAutomationId("ConversionRollbackButton"));
                Assert.AreEqual(2, buttons.Length);
                Assert.IsTrue(buttons.All(b => b.IsEnabled && Text(b) == "Restore original track"));
                Assert.IsFalse(HasVisibleStackedOriginalLabel(dev), "Wide summary should stay side by side.");
                Capture(dev, "conversion-summary-wide.png");

                // Shrink below the 640 px breakpoint while the dialog stays open.
                Resize(dev, 560, 820);
                WaitUntil(() => HasVisibleStackedOriginalLabel(dev), DefaultTimeout, "comparison rows to stack below 640 px");
                var listBounds = Find(dev, "ConversionListView").BoundingRectangle;
                var windowBounds = dev.MainWindow.BoundingRectangle;
                Assert.IsTrue(listBounds.Right <= windowBounds.Right + 2,
                    $"Narrow summary overflowed window: list right {listBounds.Right}, window right {windowBounds.Right}.");
                Capture(dev, "conversion-summary-narrow.png");

                // Widen back out and verify side-by-side layout restores.
                Resize(dev, 1280, 820);
                WaitUntil(() => !HasVisibleStackedOriginalLabel(dev), DefaultTimeout, "comparison rows to unstack at wide width");
            });

            Step(dev, "rollback-undo-redo-and-undo", () =>
            {
                // Undo first row (Get Lucky).
                Invoke(OrderedRollbackButtons(dev)[0]);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionRestoredText")) is { IsOffscreen: false } banner
                    && Text(banner) == "1 track restored to its original queue item.",
                    DefaultTimeout, "restored banner after first Undo");
                WaitUntil(() => Text(OrderedRollbackButtons(dev)[0]) == "Re-apply converted track",
                    DefaultTimeout, "first row button to switch to Redo");
                WaitUntil(() => SavedRows() is [{ Source: SourceIds.Qobuz }, { Source: SourceIds.Deezer }],
                    DefaultTimeout, "first row rollback to persist in SQLite");
                Capture(dev, "conversion-summary-undone.png");

                // Redo first row.
                Invoke(OrderedRollbackButtons(dev)[0]);
                WaitUntil(() => Text(OrderedRollbackButtons(dev)[0]) == "Restore original track",
                    DefaultTimeout, "first row button to switch back to Undo");
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionRestoredText")) is not { IsOffscreen: false },
                    DefaultTimeout, "restored banner to hide after Redo");
                WaitUntil(() => SavedRows() is [{ Source: SourceIds.Deezer }, { Source: SourceIds.Deezer }],
                    DefaultTimeout, "first row redo to persist in SQLite");

                // Undo first row again and close the summary.
                Invoke(OrderedRollbackButtons(dev)[0]);
                WaitUntil(() => SavedRows() is [{ Source: SourceIds.Qobuz }, { Source: SourceIds.Deezer }],
                    DefaultTimeout, "second Undo of first row to persist in SQLite");
                CloseDialog(dev);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionTabView")) == null,
                    DefaultTimeout, "the summary dialog to close");
            });

            Step(dev, "rollback-last-summary-and-manual-readd-conflict", () =>
            {
                // Reopen through the SplitButton dropdown and confirm restored state persists in memory.
                var lastSummary = OpenLastSummaryMenu(dev);
                Assert.AreEqual("Conversion summary", Text(lastSummary));
                Assert.IsTrue(lastSummary.IsEnabled);
                Invoke(lastSummary);
                Find(dev, "ConversionTabView", DefaultTimeout);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionRestoredText")) is { IsOffscreen: false } banner
                    && Text(banner) == "1 track restored to its original queue item.",
                    DefaultTimeout, "restored banner when reopening Last summary");
                Assert.AreEqual("Re-apply converted track", Text(OrderedRollbackButtons(dev)[0]));
                CloseDialog(dev);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionTabView")) == null,
                    DefaultTimeout, "reopened summary dialog to close");

                // Manually re-add Qobuz Levels while Deezer Levels is still in the queue, then try Undo on Levels.
                AddLink(dev, SourceIds.Qobuz, $"https://open.qobuz.com/track/{track4.QobuzId}", album: false);
                WaitSaved(3);
                Navigate(dev, "Queue");

                var reopen = OpenLastSummaryMenu(dev);
                Invoke(reopen);
                Find(dev, "ConversionTabView", DefaultTimeout);
                Invoke(OrderedRollbackButtons(dev)[1]);

                WaitUntil(() =>
                {
                    var bar = TryFind(dev, cf => cf.ByAutomationId("ConversionRollbackErrorBar"));
                    if (bar == null || bar.IsOffscreen) return false;
                    var text = Text(bar) + " " + string.Join(" ", bar.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(Text));
                    return text.Contains("already in the queue", StringComparison.OrdinalIgnoreCase);
                }, DefaultTimeout, "inline conflict InfoBar inside the summary dialog");
                Capture(dev, "conversion-summary-conflict.png");

                // Neither the converted row nor the manually re-added row may be overwritten or dropped.
                var saved = SavedRows();
                Assert.AreEqual(3, saved.Length);
                Assert.AreEqual(SourceIds.Qobuz, saved[0].Source);
                Assert.AreEqual(SourceIds.Deezer, saved[1].Source);
                Assert.AreEqual(SourceIds.Qobuz, saved[2].Source);

                CloseSummaryDialog(dev);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionTabView")) == null,
                    DefaultTimeout, "summary dialog to close after conflict");
            });
        }

        // Restart the Dev app and confirm SQLite restored the exact post-rollback queue, then verify Clear resets Last summary.
        using (var dev = DevApp.Launch())
        {
            Find(dev, "SearchBox", TimeSpan.FromSeconds(60));
            Resize(dev, 1280, 820);

            Step(dev, "rollback-restart-and-clear-resets-summary", () =>
            {
                Navigate(dev, "Queue");
                var saved = WaitSaved(3);
                Assert.AreEqual(SourceIds.Qobuz, saved[0].Source);
                Assert.AreEqual(track0.QobuzId, saved[0].Id);
                Assert.AreEqual(SourceIds.Deezer, saved[1].Source);
                Assert.AreEqual(SourceIds.Qobuz, saved[2].Source);
                Assert.AreEqual(track4.QobuzId, saved[2].Id);

                // Fresh session starts with No conversion summary disabled.
                var initial = OpenLastSummaryMenu(dev);
                Assert.AreEqual("No conversion summary", Text(initial));
                Assert.IsFalse(initial.IsEnabled);
                CloseLastSummaryMenu(dev);

                // Run two disjoint conversions and confirm Conversion summary accumulates both runs, then Clear Queue resets it.
                QueueConversionUiTests.Convert(dev, ["Qobuz"], "Deezer");
                Find(dev, "SuccessTab").Patterns.SelectionItem.Pattern.Select();
                WaitUntil(() => FindAll(dev, cf => cf.ByAutomationId("ConversionComparisonRow")).Length == 2,
                    DefaultTimeout, "two comparison rows after first post-restart conversion");
                CloseDialog(dev);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionTabView")) == null,
                    DefaultTimeout, "post-restart summary dialog to close");

                var track2 = Fixtures.Tracks[2]; // Beyonce, Halo
                AddLink(dev, SourceIds.Qobuz, $"https://open.qobuz.com/track/{track2.QobuzId}", album: false);
                WaitSaved(3);
                Navigate(dev, "Queue");
                QueueConversionUiTests.Convert(dev, ["Qobuz"], "Deezer");
                Find(dev, "SuccessTab").Patterns.SelectionItem.Pattern.Select();
                WaitUntil(() => FindAll(dev, cf => cf.ByAutomationId("ConversionComparisonRow")).Length == 3,
                    DefaultTimeout, "three cumulative comparison rows across both runs");
                CloseDialog(dev);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionTabView")) == null,
                    DefaultTimeout, "second run summary dialog to close");

                var enabled = OpenLastSummaryMenu(dev);
                Assert.AreEqual("Conversion summary", Text(enabled));
                Assert.IsTrue(enabled.IsEnabled);
                CloseLastSummaryMenu(dev);

                QueueConversionUiTests.ClearQueue(dev);

                var cleared = OpenLastSummaryMenu(dev);
                Assert.AreEqual("No conversion summary", Text(cleared));
                Assert.IsFalse(cleared.IsEnabled, "Clearing the queue must clear and disable Conversion summary.");
                CloseLastSummaryMenu(dev);
            });
        }
    }

    private static void CloseSummaryDialog(DevApp dev)
    {
        // InfoBar's dismiss button also uses AutomationId="CloseButton"; the dialog's footer Close button is last in tree order.
        var button = FindAll(dev, cf => cf.ByAutomationId("CloseButton")).Last();
        Invoke(button);
    }

    private static AutomationElement OpenLastSummaryMenu(DevApp dev)
    {
        var split = Find(dev, "ConvertDialogOpenButton");
        split.Patterns.ExpandCollapse.Pattern.Expand();
        return Find(dev, "LastConversionResultsMenuItem", DefaultTimeout);
    }

    private static void CloseLastSummaryMenu(DevApp dev)
    {
        var split = TryFind(dev, cf => cf.ByAutomationId("ConvertDialogOpenButton"));
        if (split != null && split.Patterns.ExpandCollapse.IsSupported
            && split.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Expanded)
        {
            split.Patterns.ExpandCollapse.Pattern.Collapse();
        }
        else
        {
            Keyboard.Press(VirtualKeyShort.ESCAPE);
        }
        WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("LastConversionResultsMenuItem")) is not { IsOffscreen: false },
            DefaultTimeout, "Last summary flyout to close");
    }

    private static AutomationElement[] OrderedRollbackButtons(DevApp dev) =>
        FindAll(dev, cf => cf.ByAutomationId("ConversionRollbackButton"))
            .OrderBy(button => button.BoundingRectangle.Top)
            .ToArray();

    private static bool HasVisibleStackedOriginalLabel(DevApp dev) =>
        Find(dev, "ConversionListView")
            .FindAllDescendants(cf => cf.ByControlType(ControlType.Text).And(cf.ByName("Original")))
            .Any(text => !text.IsOffscreen && text.BoundingRectangle.Height > 0);

    private static void Resize(DevApp dev, int width, int height)
    {
        using var process = Process.GetProcessById(dev.App.ProcessId);
        Assert.IsTrue(MoveWindow(process.MainWindowHandle, 40, 40, width, height, repaint: true), "Could not resize the guest window.");
    }
}
