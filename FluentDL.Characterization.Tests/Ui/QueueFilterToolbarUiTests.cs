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

/// <summary>
/// Real-window FlaUI checks for Queue toolbar SplitButton sizing/stacking and zero-match filter behavior,
/// covering rendered WinUI template geometry that offline unit tests cannot measure.
/// </summary>
[TestClass]
[TestCategory("UI")]
[TestCategory("Workflow")]
[DoNotParallelize]
public class QueueFilterToolbarUiTests
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);

    [TestMethod]
    [Timeout(6 * 60 * 1000)]
    public void QueueToolbarSplitButtonAlignsAcrossBreakpointsAndZeroMatchFilterPreservesLastSummary()
    {
        RequireSandbox();
        if (Environment.UserName != "WDAGUtilityAccount")
            Assert.Inconclusive("Window resizing UI tests are restricted to Windows Sandbox.");

        using var settings = new CatalogWorkflowUiTests.Profile();
        var track0 = Fixtures.Tracks[0]; // Daft Punk, Get Lucky

        using var dev = DevApp.Launch();
        Find(dev, "SearchBox", TimeSpan.FromSeconds(60));
        Resize(dev, 1200, 820);
        QueueConversionUiTests.ClearQueue(dev);

        try
        {
            Step(dev, "filter-toolbar-seed", () =>
            {
                AddLink(dev, SourceIds.Qobuz, $"https://open.qobuz.com/track/{track0.QobuzId}", album: false);
                AddLink(dev, SourceIds.Qobuz, $"https://open.qobuz.com/album/{Fixtures.QobuzAlbumId}", album: true);
                WaitSaved(2);
                Navigate(dev, "Queue");
                // Run one conversion so Last summary is enabled before testing zero-match filtering.
                QueueConversionUiTests.Convert(dev, ["Qobuz"], "Deezer");
                CloseDialog(dev);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionTabView")) == null, DefaultTimeout, "summary dialog to close");
            });

            Step(dev, "filter-toolbar-breakpoint-sweep", () =>
            {
                // Activate a filter so QueueFilterBadge is visible in the toolbar width calculation.
                Invoke(Find(dev, "QueueFilterButton"));
                var box = Find(dev, "QueueFilterText", DefaultTimeout);
                box.Focus();
                box.AsTextBox().Text = "Random";
                Keyboard.Press(VirtualKeyShort.ESCAPE);
                WaitUntil(() => Find(dev, "QueueFilterButton").FindFirstDescendant(cf => cf.ByAutomationId("ValueTextBlock")) is { IsOffscreen: false } badge
                    && Text(badge) == "1",
                    DefaultTimeout, "active filter badge");

                string[] actionIds = ["QueueFilterButton", "ConvertDialogOpenButton", "DownloadAllButton", "ClearButton", "QueueMoreActionsButton"];
                foreach (var width in new[] { 1200, 960, 800, 720, 640, 580, 520, 460, 1200 })
                {
                    Resize(dev, width, 820);
                    Thread.Sleep(250);
                    var windowBounds = dev.MainWindow.BoundingRectangle;
                    var info = Find(dev, "CountTextButton").BoundingRectangle;
                    var rects = actionIds.Select(id => (Id: id, Rect: Find(dev, id).BoundingRectangle)).ToArray();

                    var minTop = rects.Min(r => r.Rect.Top);
                    var maxTop = rects.Max(r => r.Rect.Top);
                    Assert.IsTrue(maxTop - minTop <= 6,
                        $"At width {width}, toolbar actions wrapped across multiple rows (tops: {string.Join(", ", rects.Select(r => $"{r.Id}={r.Rect.Top}"))}).");

                    foreach (var (id, rect) in rects)
                    {
                        Assert.IsTrue(rect.Right <= windowBounds.Right + 2,
                            $"At width {width}, {id} clipped right edge ({rect.Right} > {windowBounds.Right}).");
                    }

                    // Either every action shares the top row beside the count without overlapping it, or every action stacks below the count together.
                    var onTopRow = Math.Abs(minTop - info.Top) <= 10;
                    var stackedBelow = minTop >= info.Bottom - 2;
                    Assert.IsTrue(onTopRow || stackedBelow,
                        $"At width {width}, actions neither aligned with CountTextButton ({info.Top}..{info.Bottom}) nor stacked cleanly below (minTop={minTop}).");
                    if (onTopRow)
                    {
                        var minLeft = rects.Min(r => r.Rect.Left);
                        Assert.IsTrue(minLeft >= info.Right - 2,
                            $"At width {width}, toolbar actions overlapped CountTextButton ({minLeft} < {info.Right}).");
                    }
                    if (width is 640 or 520) Capture(dev, $"queue-toolbar-width-{width}.png");
                }
            });

            Step(dev, "filter-zero-match-preserves-last-summary", () =>
            {
                Resize(dev, 1200, 820);
                Invoke(Find(dev, "QueueFilterButton"));
                var box = Find(dev, "QueueFilterText", DefaultTimeout);
                box.Focus();
                box.AsTextBox().Text = "zzzz-no-such-track";
                Keyboard.Press(VirtualKeyShort.ESCAPE);

                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("QueueFilterEmptyClear")) is { IsOffscreen: false },
                    DefaultTimeout, "empty filter state");
                Assert.IsFalse(Find(dev, "ClearButton").IsEnabled, "Clear must be disabled when zero rows match.");

                // Clicking the primary half of Convert must show a warning InfoBar instead of opening ConversionDialog with disabled inputs.
                var convertButton = Find(dev, "ConvertDialogOpenButton");
                Assert.IsTrue(convertButton.IsEnabled, "Convert SplitButton must stay enabled so its Last summary dropdown remains reachable.");
                Invoke(convertButton);
                WaitUntil(() => TryFind(dev, cf => cf.ByName("No shown tracks match the active filter.")) != null,
                    DefaultTimeout, "zero-match Convert warning InfoBar");
                Assert.IsNull(TryFind(dev, cf => cf.ByAutomationId("OutputComboBox")),
                    "Zero-match primary Convert click must not open ConversionDialog.");

                // Dropdown Conversion summary must remain enabled and reopen the summary.
                var split = Find(dev, "ConvertDialogOpenButton");
                split.Patterns.ExpandCollapse.Pattern.Expand();
                var lastSummary = Find(dev, "LastConversionResultsMenuItem", DefaultTimeout);
                Assert.AreEqual("Conversion summary", Text(lastSummary));
                Assert.IsTrue(lastSummary.IsEnabled, "Conversion summary must remain accessible under a zero-match filter.");
                Invoke(lastSummary);
                Find(dev, "ConversionTabView", DefaultTimeout);
                CloseDialog(dev);
                WaitUntil(() => TryFind(dev, cf => cf.ByAutomationId("ConversionTabView")) == null, DefaultTimeout, "summary dialog to close");

                // Clear filter restores normal rows and re-enables Clear.
                Invoke(Find(dev, "QueueFilterEmptyClear"));
                WaitUntil(() => Find(dev, "ClearButton").IsEnabled, DefaultTimeout, "Clear button to re-enable after clearing filter");
            });
        }
        finally
        {
            try
            {
                if (TryFind(dev, cf => cf.ByAutomationId("QueueFilterEmptyClear")) is { IsOffscreen: false } emptyClear)
                {
                    Invoke(emptyClear);
                }
                else if (TryFind(dev, cf => cf.ByAutomationId("QueueFilterButton")) is { } filterBtn
                    && filterBtn.FindFirstDescendant(cf => cf.ByAutomationId("ValueTextBlock")) is { IsOffscreen: false })
                {
                    Invoke(filterBtn);
                    Invoke(Find(dev, "QueueFilterClear", TimeSpan.FromSeconds(5)));
                    Keyboard.Press(VirtualKeyShort.ESCAPE);
                }
                QueueConversionUiTests.ClearQueue(dev);
            }
            catch
            {
                // Preserve any original test assertion failure instead of masking it during cleanup.
            }
        }
    }

    private static void Resize(DevApp dev, int width, int height)
    {
        using var process = Process.GetProcessById(dev.App.ProcessId);
        Assert.IsTrue(MoveWindow(process.MainWindowHandle, 40, 40, width, height, repaint: true), "Could not resize the guest window.");
    }
}
