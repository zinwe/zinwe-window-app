using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Zinwe.Agent.Core.Chat;
using Zinwe.Agent.Core.Messages;

namespace Zinwe.Agent.Tray.Views;

/// <summary>
/// v1.7 · TASK-07 · the files of a task (boards WinTaskDetail <c>yourturn</c>, WinTasks, WinAddTodo <c>addTaskFiles</c>):
/// "Files · 3" in the open task (each: type tile, name, size · from Ananya / kept on your PC, or "Opens while Karan’s PC is
/// on"; Open; ✕ on the member's own), "Add a file" (the v1.5 attach menu, Document · Photos: no video on a task, L38), the
/// note under it; the paperclip and count on a card; the sheet's Files (optional) list.
/// </summary>
internal static class TaskFilesView
{
    private const string IcoDoc = "M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8zM14 3v5h5M9 13h6M9 17h6";
    private const string IcoPhoto = "M5 4h14a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1zM9 10.5a1.5 1.5 0 1 0 0-3 1.5 1.5 0 0 0 0 3zM20 15l-5-5-10 10";

    /// <summary>The task attach menu's entries, in order: the words, photos or not, the icon.</summary>
    internal static readonly (string Label, bool Photos, string Icon)[] Choices =
        [(TaskFiles.AttachDocument, false, IcoDoc), (TaskFiles.AttachPhotos, true, IcoPhoto)];

    /// <summary>"Files · 3", the rows, the files on their way, "Add a file" and the note: the open task's Files section.</summary>
    public static FrameworkElement Section(TaskItem it, TrayModel m)
    {
        var files = m.TaskFilesOf(it);
        var uploads = m.TaskUploads(it);
        var stack = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
        stack.Children.Add(Tv.Caps(TaskFiles.SectionLabel(files.Count + uploads.Count)));
        foreach (var f in files)
        {
            stack.Children.Add(Row(it, m, f));
        }
        foreach (var u in uploads)
        {
            stack.Children.Add(Uploading(m, u));
        }
        if (m.CanAddTaskFiles(it))
        {
            Button? add = null;
            add = AddRow(TaskFiles.AddText, () => OpenMenu(add!, paths => AttachAsking(add!, m, it, paths), m, TrayModel.TaskFileKey(it)));
            stack.Children.Add(add);
        }
        // v1.8: with Drive connected, the note says where new files go (a private task's PC files stay on the PC).
        var note = Ui.Text(m.TaskFilesNote(it), 12.5, fg: "Z.Muted", wrap: true);
        note.Margin = new Thickness(0, 8, 0, 0);
        stack.Children.Add(note);
        AutomationProperties.SetName(stack, TaskFiles.SectionLabel(files.Count + uploads.Count));
        return stack;
    }

    /// <summary>
    /// Files picked, dropped or pasted onto task <paramref name="it"/>: they go on it, or (an "Ask each time" rule on a team
    /// task) the ask sheet opens over <paramref name="host"/> first and they go with the member's choice.
    /// </summary>
    internal static bool AttachAsking(FrameworkElement host, TrayModel m, TaskItem it, IReadOnlyList<string> paths)
    {
        var queued = m.AttachToTask(it, paths);
        if (!queued && m.DriveAsking is not null)
        {
            DriveViews.ShowAsk(host, m, () => { });
        }
        return queued;
    }

    private static Border Card(UIElement child) => new Border
    {
        CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(8, 7, 8, 7),
        Margin = new Thickness(0, 6, 0, 0), Child = child,
    }.Res(Border.BackgroundProperty, "Z.Surface").Res(Border.BorderBrushProperty, "Z.Line");

    /// <summary>One file: tile · name and its line · Open (when it can open) · ✕ (the member's own).</summary>
    internal static FrameworkElement Row(TaskItem it, TrayModel m, ChatFile f)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var stateLine = TaskFiles.StateLine(f, m.Now);
        var gone = stateLine == ChatFiles.NotSharedText;
        var tile = Ui.Tile(FileCard.IconData(ChatFiles.IconKind(f.Name)), 36, gone ? "Z.Fill" : "Z.OrangeTint", gone ? "Z.Muted" : "Z.OrangeInk", 9, 18);
        tile.Margin = new Thickness(0, 0, 10, 0);
        tile.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(tile);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = Ui.Text(f.Name, 13.5, FontWeights.SemiBold, gone ? "Z.Muted" : "Z.Ink", trim: true);
        name.ToolTip = f.Name;
        texts.Children.Add(name);
        var download = m.DownloadOf(f);
        if (m.RefusedDetach(it, f) is { } refused)
        {
            return RefusedRow(m, f, refused, texts, grid);
        }
        // v1.8 (board WinTaskDetail taskDrive): my own upload to Drive shows its percent and a bar, with Cancel (or Try
        // again after a failure); a Drive file gets the Drive mark before "245 KB · Opens anywhere".
        var upload = stateLine is null && f.Mine == true ? m.DriveUploadOf(f.Id) : null;
        var line = stateLine ?? (download is { Busy: true }
            ? download.State == Core.Chat.FileState.Waiting ? TaskFiles.OpensWhileText(f.FirstName()) : "Downloading…"
            : m.DriveTaskMeta(f) ?? TaskFiles.Meta(f)); // v1.8: "245 KB · Opens anywhere"
        var warn = (stateLine is not null && !gone) || upload is { State: DriveUploadState.Failed or DriveUploadState.Cancelled };
        var lineText = Ui.Text(line, 12, fg: warn ? "Z.WarnInk" : "Z.Muted", trim: true);
        lineText.ToolTip = line;
        if (stateLine is null && upload is null && f.OpensAnywhereNow && m.DriveAware)
        {
            var meta = new StackPanel { Orientation = Orientation.Horizontal };
            var mark = Ui.Glyph(DriveViews.IcoDrive, 12, "Z.Ok", 1.8);
            mark.Margin = new Thickness(0, 0, 4, 0);
            mark.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(mark, DriveFiles.OnDriveBadge);
            meta.Children.Add(mark);
            meta.Children.Add(lineText);
            texts.Children.Add(meta);
        }
        else
        {
            texts.Children.Add(lineText);
        }
        if (upload is { State: DriveUploadState.Uploading } up)
        {
            texts.Children.Add(DriveViews.Bar(up.Percent, DriveFiles.UploadingName(f.Name, up.Percent)));
        }
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (upload is { State: DriveUploadState.Uploading or DriveUploadState.Waiting })
        {
            var cancel = Tv.Btn(DriveFiles.CancelText, false, () => m.CancelDriveUpload(f.Id), DriveFiles.CancelName(f.Name), compact: true);
            cancel.Margin = new Thickness(8, 0, 0, 0);
            tools.Children.Add(cancel);
        }
        else if (upload is { State: DriveUploadState.Failed })
        {
            var retry = Tv.Btn(DriveFiles.TryAgainText, true, () => m.RetryDriveUpload(f.Id), DriveFiles.TryAgainText + " " + f.Name, compact: true);
            retry.Margin = new Thickness(8, 0, 0, 0);
            tools.Children.Add(retry);
        }
        else if (stateLine is null && download is not { Busy: true } && upload is not { State: DriveUploadState.Cancelled })
        {
            var open = Tv.Btn("Open", false, () => m.OpenTaskFile(f, f.FirstName()), "Open " + f.Name, compact: true);
            open.Margin = new Thickness(8, 0, 0, 0);
            tools.Children.Add(open);
        }
        if (f.Mine == true && m.CanAddTaskFiles(it))
        {
            var x = Tv.Icon(Tv.IcoX, () => m.RemoveTaskFile(it, f), TaskFiles.RemoveText + " " + f.Name, "Transparent", 11, "Z.Ink2", 2.4);
            x.Margin = new Thickness(4, 0, 0, 0);
            tools.Children.Add(x);
        }
        Grid.SetColumn(tools, 2);
        grid.Children.Add(tools);
        var card = Card(grid);
        AutomationProperties.SetName(card, f.Name + ", " + line);
        return card;
    }

    /// <summary>
    /// A file the member tried to take off the task and the backend refused: it is still on the task. The row says why
    /// (the backend's words, or "Couldn't remove it from the task."), with Retry and ✕ (keep it on the task, stop trying).
    /// </summary>
    private static FrameworkElement RefusedRow(TrayModel m, ChatFile f, OutboxReply refused, StackPanel texts, Grid grid)
    {
        var line = string.IsNullOrWhiteSpace(refused.Error) ? TaskFiles.NotRemovedText : refused.Error!;
        var status = Ui.Text(line, 12, FontWeights.SemiBold, "Z.RedText", wrap: true);
        texts.Children.Add(status);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var retry = Tv.Btn("Retry", true, () => m.RetryFile(refused), "Retry removing " + f.Name, compact: true);
        retry.Margin = new Thickness(8, 0, 4, 0);
        tools.Children.Add(retry);
        tools.Children.Add(Tv.Icon(Tv.IcoX, () => m.RemoveFile(refused), TaskFiles.KeepOnTaskText + " " + f.Name, "Transparent", 11, "Z.Ink2", 2.4));
        Grid.SetColumn(tools, 2);
        grid.Children.Add(tools);
        var card = Card(grid);
        AutomationProperties.SetName(card, f.Name + ", " + line);
        return card;
    }

    /// <summary>A file on its way to the task: "Adding…", or the reason it failed with Retry · Remove.</summary>
    internal static FrameworkElement Uploading(TrayModel m, OutboxReply item)
    {
        var name = item.FileName ?? "file";
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tile = Ui.Tile(FileCard.IconData(ChatFiles.IconKind(name)), 36, "Z.OrangeTint", "Z.OrangeInk", 9, 18);
        tile.Margin = new Thickness(0, 0, 10, 0);
        tile.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(tile);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Ui.Text(name, 13.5, FontWeights.SemiBold, "Z.Ink", trim: true));
        var line = item.Refused ? item.Error ?? ChatFiles.FailedText : ChatFiles.FormatSize(item.FileSize ?? 0) + " · Adding…";
        var status = Ui.Text(line, 12, item.Refused ? FontWeights.SemiBold : FontWeights.Normal, item.Refused ? "Z.RedText" : "Z.Muted", wrap: item.Refused);
        if (!item.Refused)
        {
            Motion.Breathe(status);
        }
        texts.Children.Add(status);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        if (item.Refused)
        {
            var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var retry = Tv.Btn("Retry", true, () => m.RetryFile(item), "Retry adding " + name, compact: true);
            retry.Margin = new Thickness(8, 0, 4, 0);
            tools.Children.Add(retry);
            tools.Children.Add(Tv.Icon(Tv.IcoX, () => m.RemoveFile(item), TaskFiles.RemoveText + " " + name, "Transparent", 11, "Z.Ink2", 2.4));
            Grid.SetColumn(tools, 2);
            grid.Children.Add(tools);
        }
        var card = Card(grid);
        AutomationProperties.SetName(card, name + ", " + line);
        return card;
    }

    /// <summary>The dashed "Add a file" / "Add files" row.</summary>
    internal static Button AddRow(string label, Action run)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var clip = Ui.Glyph(Ui.Icon.Clip, 15, "Z.Ink", 2);
        clip.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(clip);
        row.Children.Add(Ui.Text(label, 13.5, FontWeights.SemiBold, "Z.Ink"));
        var frame = new Rectangle { RadiusX = 10, RadiusY = 10, StrokeThickness = 1.2, StrokeDashArray = [4, 3], IsHitTestVisible = false };
        frame.SetResourceReference(Shape.StrokeProperty, "Z.Line2");
        var cell = new Grid { MinHeight = 42, Margin = new Thickness(0, 8, 0, 0), Background = Brushes.Transparent };
        cell.Children.Add(frame);
        cell.Children.Add(row);
        var b = Tv.Bare(cell, run, label);
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return b;
    }

    /// <summary>The task attach menu (Document · Photos), each the Windows picker with multi-select.</summary>
    /// <remarks>v1.8: with Drive connected and a <paramref name="driveTarget"/>, "From Drive" too (no videos on a task).</remarks>
    public static void OpenMenu(UIElement at, Func<IReadOnlyList<string>, bool> take, TrayModel? m = null, string? driveTarget = null)
    {
        var menu = new ContextMenu { PlacementTarget = at, Placement = PlacementMode.Bottom };
        MenuItem? pendingDrive = null;
        if (m is not null && DriveEntry(m, driveTarget) is { } entry && at is FrameworkElement host)
        {
            // Board WinTaskDetail taskDriveMenu: "From Drive" with its line; turned off, with why, while Drive isn't connected.
            var header = new StackPanel();
            header.Children.Add(Ui.Text(entry.Label, 13.5));
            header.Children.Add(Ui.Text(entry.Sub ?? "", 11.5, fg: "Z.Muted", wrap: true));
            var drive = new MenuItem { Header = header, Icon = Ui.Glyph(DriveViews.IcoDrive, 16, "Z.Ink2", 1.8), IsEnabled = entry.Enabled };
            drive.Click += (_, _) =>
            {
                if (m.OpenDrivePicker(driveTarget!, forTask: true))
                {
                    DriveViews.ShowPicker(host, m);
                }
            };
            AutomationProperties.SetName(drive, entry.Label + ". " + entry.Sub);
            pendingDrive = drive;
        }
        foreach (var (label, photos, icon) in Choices)
        {
            var item = new MenuItem { Header = label, Icon = Ui.Glyph(icon, 16, "Z.Ink2", 2) };
            item.Click += (_, _) =>
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = label, CheckFileExists = true, Multiselect = true, Filter = TaskFiles.PickerFilter(photos),
                };
                if (dialog.ShowDialog(Window.GetWindow(at)) == true && dialog.FileNames.Length > 0)
                {
                    take(dialog.FileNames);
                }
            };
            AutomationProperties.SetName(item, label);
            menu.Items.Add(item);
        }
        if (pendingDrive is not null)
        {
            menu.Items.Add(pendingDrive); // Document · Photos · From Drive (board taskDrive)
        }
        menu.IsOpen = true;
    }

    /// <summary>
    /// The task menu's "From Drive" (null without Drive here, or with nowhere to put a file): on, with "Files already shared
    /// in Zinwe", while Drive is connected; else off, with "Kitecrest hasn’t connected Google Drive yet".
    /// </summary>
    internal static DriveViews.MenuEntry? DriveEntry(TrayModel m, string? driveTarget) =>
        !m.DriveAware || driveTarget is null ? null
            : new(DriveViews.MenuEntry.Drive, DriveFiles.FromDrive,
                m.DriveConnected ? DriveFiles.FromDriveSub : DriveFiles.DriveOffSub(m.Status?.CompanyName), m.DriveConnected);

    /// <summary>A Drive file picked on the add sheet: tile, name, "412 KB · On Drive · opens anywhere", ✕.</summary>
    private static FrameworkElement SheetDriveRow(TrayModel m, DriveSearchResult d)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tile = Ui.Tile(FileCard.IconData(ChatFiles.IconKind(d.File.Name)), 36, "Z.OrangeTint", "Z.OrangeInk", 9, 18);
        tile.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(tile);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Ui.Text(d.File.Name, 13.5, FontWeights.SemiBold, "Z.Ink", trim: true));
        texts.Children.Add(Ui.Text(ChatFiles.FormatSize(d.File.Size) + " · " + DriveFiles.OnDriveText, 12, fg: "Z.Muted"));
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var x = Tv.Icon(Tv.IcoX, () => m.RemoveSheetDrive(d.File.Id), TaskFiles.RemoveText + " " + d.File.Name, "Transparent", 11, "Z.Ink2", 2.4);
        x.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(x, 2);
        grid.Children.Add(x);
        return Card(grid);
    }

    /// <summary>The card's paperclip and count ("3 files"), or null when the task has none.</summary>
    public static FrameworkElement? Clip(int count)
    {
        if (count <= 0)
        {
            return null;
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        row.Children.Add(Ui.Glyph(Ui.Icon.Clip, 13, "Z.Muted", 2));
        var n = Ui.Text(count.ToString(System.Globalization.CultureInfo.InvariantCulture), 11.5, FontWeights.SemiBold, "Z.Muted");
        n.Margin = new Thickness(4, 0, 0, 0);
        n.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(n);
        AutomationProperties.SetName(row, TaskFiles.CountLabel(count));
        row.ToolTip = TaskFiles.CountLabel(count);
        return row;
    }

    /// <summary>The add-task sheet's Files (optional): a row per picked file (tile, name, size, ✕), "Add files", the note.</summary>
    public static FrameworkElement SheetList(TrayModel m)
    {
        var stack = new StackPanel();
        foreach (var path in m.Form.FileList)
        {
            long size = 0;
            try
            {
                size = new FileInfo(path).Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // shown without its size
            }
            var name = System.IO.Path.GetFileName(path);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var tile = Ui.Tile(FileCard.IconData(ChatFiles.IconKind(name)), 36, "Z.OrangeTint", "Z.OrangeInk", 9, 18);
            tile.Margin = new Thickness(0, 0, 10, 0);
            grid.Children.Add(tile);
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(Ui.Text(name, 13.5, FontWeights.SemiBold, "Z.Ink", trim: true));
            texts.Children.Add(Ui.Text(ChatFiles.FormatSize(size) + (m.DriveConnected ? " · " + DriveFiles.StaysOnPc : ""), 12, fg: "Z.Muted"));
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);
            var x = Tv.Icon(Tv.IcoX, () => m.RemoveSheetFile(path), TaskFiles.RemoveText + " " + name, "Transparent", 11, "Z.Ink2", 2.4);
            x.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(x, 2);
            grid.Children.Add(x);
            stack.Children.Add(Card(grid));
        }
        Button? add = null;
        foreach (var d in m.Form.DriveList)
        {
            stack.Children.Add(SheetDriveRow(m, d)); // v1.8: picked "From Drive"
        }
        add = AddRow(m.Form.FileList.Count + m.Form.DriveList.Count > 0 ? DriveFiles.AddMoreFiles : TaskFiles.AddFilesText,
            () => OpenMenu(add!, paths => m.AddSheetFiles(paths), m, TrayModel.SheetTarget));
        stack.Children.Add(add);
        var note = Ui.Text(m.DriveConnected ? DriveFiles.AddSheetNote : TaskFiles.SheetNote, 12, fg: "Z.Muted", wrap: true); // board: only while Drive is connected
        note.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(note);
        return stack;
    }
}
