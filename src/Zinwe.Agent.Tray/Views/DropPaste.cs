using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.7 · WA-03 (Should) · paste or drag a file into any chat or task (boards WinChat <c>chatDrop</c>, WinTaskDetail
/// <c>taskDrop</c>, DECISIONS L44: paste works in the chat composer AND an open task). Files dragged in from Explorer go
/// where the paperclip would put them (the chat's send tray, the task's files, the add-task sheet's list). Ctrl+V of a
/// copied file does the same; a copied picture (a screenshot) is saved as a PNG in the member's own "pasted" folder first.
/// The tray never reads the files: it only hands their paths on, and the usual limits and refusals apply.
/// </summary>
internal static class DropPaste
{
    private const string IcoUpload = "M12 15V4M7 9l5-5 5 5M5 15v3a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2v-3";

    /// <summary>Pasted pictures are kept as long as a shared file is (30 days), then go.</summary>
    public static readonly TimeSpan KeepPasted = TimeSpan.FromDays(31);

    /// <summary>The drop zone: a dashed orange frame over the thread or the task, an upload mark, the title and the notes.</summary>
    public static FrameworkElement Zone(string title, string note, string? second = null)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 24, 0) };
        var disc = Ui.Tile(IcoUpload, 48, "Z.OrangeTint", "Z.Ink", 24, 20);
        disc.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(disc);
        var head = Ui.Text(title, 15, FontWeights.Bold, "Z.Ink", wrap: true);
        head.TextAlignment = TextAlignment.Center;
        head.Margin = new Thickness(0, 14, 0, 4);
        stack.Children.Add(head);
        var line = Ui.Text(note, 12.5, fg: "Z.Ink2", wrap: true);
        line.TextAlignment = TextAlignment.Center;
        stack.Children.Add(line);
        if (second is { Length: > 0 })
        {
            var more = Ui.Text(second, 12, fg: "Z.Muted", wrap: true);
            more.TextAlignment = TextAlignment.Center;
            more.Margin = new Thickness(0, 8, 0, 0);
            stack.Children.Add(more);
        }
        var frame = new Rectangle { RadiusX = 14, RadiusY = 14, StrokeThickness = 2, StrokeDashArray = [4, 3], IsHitTestVisible = false };
        frame.SetResourceReference(Shape.StrokeProperty, "Z.Orange");
        frame.SetResourceReference(Shape.FillProperty, "Z.Surface");
        var inner = new Grid { Margin = new Thickness(10) };
        inner.Children.Add(frame);
        inner.Children.Add(stack);
        var veil = new Border { Child = inner, IsHitTestVisible = false }.Res(Border.BackgroundProperty, "Z.DimCard");
        AutomationProperties.SetName(veil, title);
        AutomationProperties.SetLiveSetting(veil, AutomationLiveSetting.Polite);
        return veil;
    }

    /// <summary>The paths of a drag from Explorer (files only, folders left out), or null when it carries none.</summary>
    public static IReadOnlyList<string>? DroppedFiles(IDataObject? data)
    {
        try
        {
            if (data?.GetDataPresent(DataFormats.FileDrop) != true || data.GetData(DataFormats.FileDrop) is not string[] paths)
            {
                return null;
            }
            var files = paths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToList();
            return files.Count > 0 ? files : null;
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Drag and drop onto <paramref name="target"/>: while files are dragged over it the zone shows in
    /// <paramref name="host"/>; a drop hands their paths to <paramref name="take"/>. <paramref name="zone"/> null = this
    /// place takes no files now (the cursor says no).
    /// </summary>
    public static void Wire(FrameworkElement target, ContentControl host, Func<FrameworkElement?> zone, Action<IReadOnlyList<string>> take)
    {
        target.AllowDrop = true;
        void Hide()
        {
            host.Content = null;
            host.Visibility = Visibility.Collapsed;
        }
        void Over(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (DroppedFiles(e.Data) is null || zone() is not { } z)
            {
                e.Effects = DragDropEffects.None;
                Hide();
                return;
            }
            e.Effects = DragDropEffects.Copy;
            if (host.Content is null)
            {
                host.Content = z;
                host.Visibility = Visibility.Visible;
            }
        }
        target.PreviewDragEnter += Over;
        target.PreviewDragOver += Over;
        target.PreviewDragLeave += (_, e) =>
        {
            // Leaving one child for another raises this too: hide only when the mouse really left the target.
            var at = e.GetPosition(target);
            if (at.X <= 0 || at.Y <= 0 || at.X >= target.ActualWidth || at.Y >= target.ActualHeight)
            {
                Hide();
            }
        };
        target.PreviewDrop += (_, e) =>
        {
            Hide();
            if (DroppedFiles(e.Data) is { } files && zone() is not null)
            {
                e.Handled = true;
                take(files);
            }
        };
    }

    /// <summary>
    /// Ctrl+V (and the box's own Paste) on <paramref name="target"/> with a copied file or picture: they go to
    /// <paramref name="take"/> instead of the text box. Copied words paste as words, as before. <paramref name="folder"/> is
    /// where a pasted picture is saved.
    /// </summary>
    public static void WirePaste(UIElement target, Func<bool> can, Func<string> folder, Action<IReadOnlyList<string>> take)
    {
        CommandManager.AddPreviewCanExecuteHandler(target, (_, e) =>
        {
            if (e.Command == ApplicationCommands.Paste && can() && HasFiles())
            {
                e.CanExecute = true;
                e.Handled = true;
            }
        });
        // Ctrl+V where no text box has the keyboard (an open task's buttons): nothing routes Paste there, so the key does.
        target.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase
                && can() && HasFiles())
            {
                e.Handled = true;
                if (FromClipboard(folder()) is { Count: > 0 } files)
                {
                    take(files);
                }
            }
        };
        CommandManager.AddPreviewExecutedHandler(target, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste || !can() || !HasFiles())
            {
                return;
            }
            e.Handled = true;
            if (FromClipboard(folder()) is { Count: > 0 } files)
            {
                take(files);
            }
        });
    }

    /// <summary>The clipboard holds files or a picture, and no words (words paste as words).</summary>
    public static bool HasFiles()
    {
        try
        {
            return !Clipboard.ContainsText() && (Clipboard.ContainsFileDropList() || Clipboard.ContainsImage());
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The copied files, or the copied picture saved into <paramref name="folder"/>. Empty when neither can be had.</summary>
    public static IReadOnlyList<string> FromClipboard(string folder)
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                return [.. Clipboard.GetFileDropList().Cast<string>().Where(File.Exists)];
            }
            if (Clipboard.GetImage() is { } image && SavePicture(image, folder) is { } path)
            {
                return [path];
            }
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            // the clipboard is busy with another app: nothing pasted
        }
        return [];
    }

    /// <summary>A pasted picture as "Pasted picture 2026-12-22 13.05.12.png" in <paramref name="folder"/> (old ones swept). Null on failure.</summary>
    public static string? SavePicture(BitmapSource image, string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Audio.VoiceRecorder.Sweep(folder, KeepPasted);
            var name = "Pasted picture " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture);
            var path = System.IO.Path.Combine(folder, name + ".png");
            for (var i = 2; File.Exists(path); i++)
            {
                path = System.IO.Path.Combine(folder, $"{name} ({i}).png");
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                encoder.Save(stream);
            }
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException
            or ArgumentException)
        {
            return null;
        }
    }

    // ---- Words (WinChat chatDrop / WinTaskDetail taskDrop) ---------------------------------------------------------------

    public static string ChatDropTitle(string? to) => string.IsNullOrWhiteSpace(to) ? "Drop files to send" : $"Drop files to send to {to.Trim()}";
    public const string ChatDropNote = "Up to 10 files at a time. You can add a message before you send.";
    public const string PasteNote = "Or paste a copied file or picture with Ctrl+V.";
}
