using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Storage;

namespace LocalWhiteboard.BoardChecks;

internal static class ShellAccessibilityChecks
{
    public static void Run()
    {
        var app = Program.CreateTestApplication();
        var apply = typeof(App).GetMethod("ApplyPalette", BindingFlags.Instance | BindingFlags.NonPublic)!;
        apply.Invoke(app, [false]);
        CheckContrast("Ink", "Surface");
        CheckContrast("Muted", "Shell");
        CheckContrast("Accent", "Shell");
        CheckContrast("OnAccent", "AccentFill");
        CheckContrast("ErrorInk", "Shell");

        var primary = new Button { Style = (Style)app.Resources["PrimaryButton"] };
        var owner = new Window { Content = primary };
        _ = new WindowInteropHelper(owner).EnsureHandle();
        Program.Require(primary.FocusVisualStyle == app.Resources["FocusRing"],
            "Primary buttons did not use the visible focus style.");
        Program.Require(((SolidColorBrush)primary.Background).Color == ResourceColor("AccentFill"),
            "The primary button did not use the normal accent fill.");

        apply.Invoke(app, [true]); // Exercise the contrast branch without modifying Windows theme settings.
        Program.Require(ResourceColor("Accent") == SystemColors.WindowTextColor &&
            ResourceColor("Muted") == SystemColors.WindowTextColor && ResourceColor("ErrorInk") == SystemColors.WindowTextColor &&
            ResourceColor("AccentFill") == SystemColors.HighlightColor && ResourceColor("OnAccent") == SystemColors.HighlightTextColor,
            "The contrast palette did not keep matching Windows text/background color pairs.");
        Program.Require(((SolidColorBrush)primary.Background).Color == SystemColors.HighlightColor &&
            ((SolidColorBrush)primary.Foreground).Color == SystemColors.HighlightTextColor,
            "An existing control did not update to the applied contrast palette.");

        CheckFocusRendering((Style)app.Resources["FocusRing"]);
        CheckDialog(owner);
        CheckStartupBounds();
        CheckShortcutFocusRouting();
        CheckNarrowShell(contrast => apply.Invoke(app, [contrast]));
        apply.Invoke(app, [SystemParameters.HighContrast]);
        Console.WriteLine("PASS shell contrast resource pairs, rendered two-tone focus and form UI Automation error metadata");

        Color ResourceColor(string key) => ((SolidColorBrush)app.Resources[key]).Color;

        void CheckContrast(string foreground, string background)
        {
            var luminances = new[] { Luminance(ResourceColor(foreground)), Luminance(ResourceColor(background)) };
            var ratio = (luminances.Max() + 0.05) / (luminances.Min() + 0.05);
            Program.Require(ratio >= 4.5, $"Insufficient normal text contrast for {foreground} on {background}: {ratio:F2}:1.");
        }
    }

    private static void CheckFocusRendering(Style focusStyle)
    {
        var ring = new Control { Style = focusStyle };
        ring.Measure(new Size(44, 44));
        ring.Arrange(new Rect(0, 0, 44, 44));
        ring.UpdateLayout();
        var visual = new RenderTargetBitmap(44, 44, 96, 96, PixelFormats.Pbgra32);
        visual.Render(ring);
        var pixels = new byte[44 * 4];
        visual.CopyPixels(new Int32Rect(22, 0, 1, 44), pixels, 4, 0);
        var black = false;
        var white = false;
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            if (pixels[offset + 3] != 255)
                continue;
            black |= pixels[offset] == 0 && pixels[offset + 1] == 0 && pixels[offset + 2] == 0;
            white |= pixels[offset] == 255 && pixels[offset + 1] == 255 && pixels[offset + 2] == 255;
        }
        Program.Require(black && white, "The focus indicator did not draw both contrasting rings.");
    }

    private static void CheckDialog(Window owner)
    {
        var formType = typeof(App).Assembly.GetType("LocalWhiteboard.FormWindow", throwOnError: true)!;
        var dialog = (Window)Activator.CreateInstance(formType, [owner, "Edit accessibility test", 480d, false])!;
        try
        {
            var input = (TextBox)formType.GetMethod("AddText")!.Invoke(dialog, ["Notebook title", "", false, 250])!;
            var peer = UIElementAutomationPeer.CreatePeerForElement(input);
            Program.Require(peer?.GetName() == "Notebook title" && input.Focusable &&
                AutomationProperties.GetLabeledBy(input) is Label { Content: "Notebook title" },
                "The form field is missing its UI Automation label or keyboard focus.");
            Program.Require(dialog.Content is Grid { Children.Count: 2 } layout &&
                layout.Children[0] is ScrollViewer && KeyboardNavigation.GetTabNavigation(layout) == KeyboardNavigationMode.Cycle,
                "Dialog fields must precede the action footer in a cyclic tab order.");
            const string message = "Enter a notebook title.";
            formType.GetMethod("SetValidationMessage", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, [message]);
            var error = (TextBlock)formType.GetField("error", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            var live = UIElementAutomationPeer.FromElement(error);
            Program.Require(live?.GetName() == message && live.GetLiveSetting() == AutomationLiveSetting.Assertive,
                "The form validation error has no named assertive UI Automation peer.");
            Program.Require(!owner.IsVisible && !dialog.IsVisible, "The in-process check must not show a window.");
        }
        finally
        {
            dialog.Close();
            owner.Close();
        }
    }

    private static void CheckStartupBounds()
    {
        var bounds = typeof(App).Assembly.GetType("LocalWhiteboard.StartupWindowBounds", throwOnError: true)!;
        var fitBounds = bounds.GetMethod("FitBounds", BindingFlags.Static | BindingFlags.NonPublic)!;
        Int32Rect Fit(Int32Rect opening, Int32Rect work) => (Int32Rect)fitBounds.Invoke(null, [opening, work])!;

        var guest = Fit(new Int32Rect(10, -40, 1260, 840), new Int32Rect(0, 0, 1280, 760));
        Program.Require(guest == new Int32Rect(10, 0, 1260, 760), "A 1280x800 display would clip the title bar or client.");
        var second = Fit(new Int32Rect(-1905, -70, 1890, 1260), new Int32Rect(-1920, 40, 1920, 1040));
        Program.Require(second == new Int32Rect(-1905, 40, 1890, 1040), "Per-monitor placement lost a negative screen coordinate or taskbar offset.");
        var centered = new Int32Rect(290, 55, 1260, 840);
        Program.Require(Fit(centered, new Int32Rect(0, 0, 1840, 950)) == centered, "A fitting startup window was moved.");

        var apply = bounds.GetMethod("Fit", BindingFlags.Static | BindingFlags.NonPublic)!;
        var hidden = new Window
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Width = 50_000, Height = 50_000, MinWidth = 20_000, MinHeight = 20_000
        };
        try
        {
            hidden.SourceInitialized += (_, _) => apply.Invoke(null, [hidden]);
            _ = new WindowInteropHelper(hidden).EnsureHandle();
            Program.Require(hidden.Width < 20_000 && hidden.Height < 20_000 && !hidden.IsVisible,
                "Fitting the native HWND failed to reduce an oversized startup window.");
        }
        finally
        {
            hidden.Close();
        }
        Console.WriteLine("PASS startup window bounds for 1280x800, a DPI-scaled secondary monitor and a hidden HWND");
    }

    private static void CheckShortcutFocusRouting()
    {
        Program.Require(!MainWindow.IsTextEntryOrOpenPicker(new ComboBox()),
            "A closed toolbar picker swallowed application shortcuts.");
        Program.Require(MainWindow.IsTextEntryOrOpenPicker(new ComboBox { IsEditable = true }) &&
            MainWindow.IsTextEntryOrOpenPicker(new TextBox()) && MainWindow.IsTextEntryOrOpenPicker(new ComboBoxItem()),
            "Text editing or a focused picker item lost its native keyboard handling.");
    }

    private static void CheckNarrowShell(Action<bool> applyPalette)
    {
        var scratch = Path.Combine(Path.GetTempPath(), $"LocalWhiteboard.Layout.{Guid.NewGuid():N}");
        var window = new MainWindow(new NotebookLibrary(scratch), scratch);
        var root = (FrameworkElement)window.Content;
        var search = (TextBox)window.FindName("LibrarySearch");
        var trash = (Control)window.FindName("LibraryTrash");
        var actions = (Panel)trash.Parent;
        var tools = actions.Children.OfType<Control>().Append(search).ToArray();
        var setEditor = typeof(MainWindow).GetMethod("SetEditorVisible", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var fullscreen = typeof(MainWindow).GetField("fullscreen", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var updateChrome = typeof(MainWindow).GetMethod("UpdateChrome", BindingFlags.Instance | BindingFlags.NonPublic)!;

        try
        {
            Layout(1_224, 780, 1);
            Program.Require(Math.Abs(search.TranslatePoint(default, root).Y - trash.TranslatePoint(default, root).Y) < 1,
                "The library actions wrapped even when they fit on one row.");
            CheckLibraryTargets();

            Layout(632, 361, 2);
            Program.Require(search.TranslatePoint(default, root).Y > tools[0].TranslatePoint(default, root).Y,
                "The library actions did not wrap on a 200% display.");
            CheckLibraryTargets();

            setEditor.Invoke(window, [true]);
            CheckCompactEditorLabels();
            fullscreen.SetValue(window, true);
            updateChrome.Invoke(window, null);
            var status = (TextBlock)window.FindName("FocusSaveStatus");
            var exit = (Button)window.FindName("FullscreenButton");
            status.Text = "Saved locally";
            ((TextBlock)window.FindName("SelectionStatus")).Text = "123 selected";
            Layout(632, 361, 2);
            Program.Require(VisibleBounds(status).Width >= status.ActualWidth && status.ActualWidth > 0 &&
                VisibleBounds(exit).Width >= 44 && VisibleBounds(exit).Height >= 44,
                "The focus-mode save status or Exit full screen control was clipped.");
            Program.Require(!window.IsVisible, "The layout regression must not show a live window.");
        }
        finally
        {
            window.Close();
            Directory.Delete(scratch, recursive: true);
        }

        Console.WriteLine("PASS library controls wrapped and focus-mode save status stayed visible at 200% DPI");

        void CheckCompactEditorLabels()
        {
            // Materialize the control templates before propagating the simulated root DPI.
            Layout(1_244, 714, 1);
            var marker = Descendants(root).OfType<ToggleButton>().Single(button => Equals(button.Tag, "Highlighter"));
            var pageActions = Descendants(root).OfType<Button>().Single(button => Equals(button.Tag, "PageActions"));
            foreach (var contrast in new[] { false, true })
            {
                applyPalette(contrast);
                foreach (var (width, height, scale) in new[] { (1_244d, 714d, 1d), (816d, 476d, 1.5), (632d, 361d, 2d) })
                {
                    marker.IsChecked = false;
                    Layout(width, height, scale);
                    CheckLabel(marker, "Marker", scale, contrast);
                    CheckLabel(pageActions, "Actions ▾", scale, contrast);
                    marker.IsChecked = true;
                    Layout(width, height, scale);
                    CheckLabel(marker, "Marker", scale, contrast);
                }
            }
            Console.WriteLine("PASS compact labels and their 44 DIP hit targets fit both palettes at 96, 144 and 192 DPI");
        }

        void CheckLabel(ButtonBase button, string caption, double scale, bool contrast)
        {
            var glyphs = Descendants(button).OfType<TextBlock>().Single(text => text.Text == caption);
            var dpi = VisualTreeHelper.GetDpi(glyphs);
            Program.Require(Math.Abs(dpi.DpiScaleX - scale) < 0.001, $"'{caption}' did not receive {scale * 96:F0} DPI.");
            var unconstrained = new TextBlock
            {
                Text = glyphs.Text,
                FontFamily = glyphs.FontFamily,
                FontSize = glyphs.FontSize,
                FontStyle = glyphs.FontStyle,
                FontWeight = glyphs.FontWeight,
                FontStretch = glyphs.FontStretch,
                FlowDirection = glyphs.FlowDirection
            };
            VisualTreeHelper.SetRootDpi(unconstrained, dpi);
            TextOptions.SetTextFormattingMode(unconstrained, TextOptions.GetTextFormattingMode(glyphs));
            unconstrained.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var needed = unconstrained.DesiredSize.Width;
            var visible = VisibleBounds(glyphs).Width;
            Program.Require(visible + 0.5 >= needed,
                $"'{caption}' is clipped at {scale * 96:F0} DPI ({(contrast ? "contrast" : "normal")} palette): {visible:F2} of {needed:F2} DIP.");
            var hit = VisibleBounds(button);
            Program.Require(hit.Width >= 44 && hit.Height >= 44, $"'{caption}' lost its 44 DIP hit target.");
        }

        void Layout(double width, double height, double scale)
        {
            var bounds = new Rect(0, 0, width, height);
            VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
            root.Measure(bounds.Size);
            root.Arrange(bounds);
            root.UpdateLayout();
        }

        void CheckLibraryTargets()
        {
            foreach (var control in tools)
            {
                var bounds = VisibleBounds(control);
                Program.Require(bounds.Width >= 44 && bounds.Height >= 44, $"A library control was clipped: {control}.");
            }
            Program.Require(VisibleBounds(search).Width >= search.ActualWidth,
                "Part of the library search box was clipped.");
        }

        Rect VisibleBounds(FrameworkElement control)
        {
            var area = control.TransformToAncestor(root).TransformBounds(new Rect(control.RenderSize));
            area.Intersect(new Rect(root.RenderSize));
            for (Visual current = control; !ReferenceEquals(current, root); current = (Visual)VisualTreeHelper.GetParent(current))
            {
                if (VisualTreeHelper.GetClip(current) is { } clip)
                    area.Intersect(current.TransformToAncestor(root).TransformBounds(clip.Bounds));
            }
            return area;
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static double Luminance(Color color) => 0.2126 * Linearize(color.R) +
        0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);

    private static double Linearize(byte raw)
    {
        var component = raw / 255d;
        return component <= 0.04045 ? component / 12.92 : Math.Pow((component + 0.055) / 1.055, 2.4);
    }
}
