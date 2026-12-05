namespace Zinwe.Agent.Tray.Widget;

/// <summary>
/// v1.7 (CHAT-03, DECISIONS L31) · long threads are drawn in windows: only the newest <see cref="Lines"/> lines, and
/// "Show earlier messages" at the top adds the window before them. A thread of 500 lines (each with a link, a number and
/// an "@Name") then opens in well under a second, as the web does (zinwe-frontend <c>classify.ts</c> <c>WINDOW_LINES</c>).
/// </summary>
public static class ThreadWindow
{
    /// <summary>Lines drawn per window (the web draws 200; WPF text layout of a tray bubble costs more, so 60 keeps a 500-line thread well under 1 s).</summary>
    public const int Lines = 60;

    /// <summary>The words of the button over the first drawn line.</summary>
    public const string ShowEarlier = "Show earlier messages";

    /// <summary>The first line to draw of <paramref name="total"/>, after "Show earlier messages" was pressed <paramref name="pages"/> times.</summary>
    public static int Start(int total, int pages)
    {
        var keep = (long)Lines * (1 + Math.Max(0, pages));
        return total > keep ? total - (int)keep : 0;
    }

    /// <summary>How many presses show the line at <paramref name="index"/> (a quoted reply jumped to).</summary>
    public static int PagesFor(int total, int index)
    {
        if (index < 0 || index >= total)
        {
            return 0;
        }
        var fromEnd = total - index; // 1 = the newest line
        return Math.Max(0, (fromEnd - 1) / Lines);
    }
}
