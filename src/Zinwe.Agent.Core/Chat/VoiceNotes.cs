using System.Globalization;

namespace Zinwe.Agent.Core.Chat;

/// <summary>What happens when the mic is let go (or the recording bar's buttons are pressed).</summary>
public enum VoiceRelease
{
    /// <summary>A click (pressed shorter than <see cref="VoiceNotes.HoldMs"/>): keep recording, with Cancel and Send (L35).</summary>
    Keep,
    /// <summary>Held and let go: send it.</summary>
    Send,
    /// <summary>Slid left far enough (or Esc, or the bin): nothing is sent.</summary>
    Cancel,
    /// <summary>Held, but shorter than <see cref="VoiceNotes.MinMs"/> of sound: nothing is sent, and a hint says how.</summary>
    TooShort,
}

/// <summary>
/// v1.7 · CHAT-04 · voice notes, the rules and words shared by the tray's recorder, player and chat list (the same as the
/// web's <c>src/lib/voiceNote.ts</c>, F7). DECISIONS L34: at most 2 minutes, audio/webm with Opus, and they follow the file
/// rule until Drive (they play while the sender's PC is on: "Plays when {name}'s PC is on"). L35: on a desktop the mic is
/// clicked to start, then Cancel or Send; the boards also draw the phone-style hold (release sends, slide left cancels), so
/// both work here: a press shorter than <see cref="HoldMs"/> is a click. L72 / core C46: a <c>voice_note: true</c>
/// registration carries a sound file's name (webm/ogg/oga/opus/m4a/mp4), an allowed audio type and <c>duration_s</c> ≤ 120.
/// </summary>
public static class VoiceNotes
{
    /// <summary>L34 / C46: a voice note is at most 2 minutes.</summary>
    public const int MaxSeconds = 120;

    /// <summary>Held and let go before this much sound: not a voice note (nothing is sent). Same as the web.</summary>
    public const int MinMs = 700;

    /// <summary>A press of the mic shorter than this is a click: recording goes on with Cancel and Send (L35).</summary>
    public const int HoldMs = 400;

    /// <summary>Held: slide this far left from where the mouse went down and letting go cancels (as the web's phone board).</summary>
    public const double CancelSlidePx = 96;

    /// <summary>
    /// The biggest file played as a voice note (or fetched for playing): 2 minutes is about 0.5 MB at our 32 kbit/s and
    /// about 2 MB from a browser at 128 kbit/s, so 8 MB leaves room for any real recorder. Anything bigger is a plain file
    /// card with Download: the sender's <c>duration_s</c> is only their word, and decoding a huge "note" would take the
    /// tray's memory (review win-n4n6 findings 5 and 10).
    /// </summary>
    public const long MaxPlayBytes = 8L * 1024 * 1024;

    /// <summary>A stream whose packets say more than this is not decoded at all; decoding stops at <see cref="MaxDecodeSeconds"/>.</summary>
    public const double MaxStreamSeconds = 130;

    /// <summary>The decoder never makes more sound than this (a little over the 2-minute cap, for the encoder's padding).</summary>
    public const double MaxDecodeSeconds = 125;

    /// <summary>What the recorder writes and registers (C46).</summary>
    public const string FileName = "Voice note.webm";
    public const string Mime = "audio/webm";

    /// <summary>The names a voice note may have (C46): what web, Windows and the phones record.</summary>
    public static readonly IReadOnlySet<string> Extensions =
        new HashSet<string>(["webm", "ogg", "oga", "opus", "m4a", "mp4"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Playback speeds, in the order the speed button steps through them.</summary>
    public static readonly IReadOnlyList<double> Speeds = [1, 1.5, 2];

    // ---- Words (boards WinChat chatVoice / chatVoiceCancel / chatGroup; the web's VOICE_COPY where the boards say none) ----

    public const string MicTooltip = "Record a voice note";
    public const string SlideText = "‹ Slide to cancel";
    public const string ReleaseCancelText = "Release to cancel";
    public const string NothingSentText = "Nothing is sent.";
    public const string ClickRecordingText = "Recording. Send it when you are done, or cancel.";
    public const string CappedText = "Voice notes can be up to 2 minutes. Send it, or cancel.";
    public const string TooShortText = "Hold the mic to record a voice note, or click it once to start.";
    public const string NoMicText = "Zinwe can’t use your microphone. Turn on microphone access for desktop apps in Windows Settings › Privacy › Microphone, then try again.";
    public const string NoDeviceText = "No microphone was found. Plug one in, then try again.";
    public const string MicBusyText = "Your microphone is in use by another app. Close it, then try again.";
    public const string CantPlayText = "This voice note can’t play here. Download it instead.";
    public const string DownloadText = "Download";

    /// <summary>The member's own note, sent from this PC, whose recording is no longer here (nothing else holds it).</summary>
    public const string GoneHereText = "This voice note is no longer on this PC.";
    public const string ShowInFolderText = "Show in folder";
    public const string UnavailableText = "Voice notes can’t be recorded on this PC. You can still send files.";
    public const string SilentMicText = "Zinwe hears nothing from your microphone. Check it isn’t muted, and that microphone access for desktop apps is on in Windows Settings › Privacy › Microphone.";

    /// <summary>One of the member's own notes, recorded on another of their PCs that is off now.</summary>
    public const string PlaysWhenOwnText = "Plays when your other PC is on";

    /// <summary>The bubble's name for Narrator (WinChat board aria): "Voice note from Priya, 0:14" / "Voice note from you, 0:14".</summary>
    public static string BubbleName(string? who, double? seconds) =>
        $"Voice note from {(string.IsNullOrWhiteSpace(who) ? "someone" : who.Trim())}, {Clock(seconds ?? 0)}";

    public const string PlayName = "Play the voice note";
    public const string PauseName = "Pause the voice note";
    public const string OwnKeptText = "Kept on your PC. It plays for others while your PC is on.";
    public const string CancelText = "Cancel";
    public const string SendText = "Send";
    public const string DiscardText = "Discard voice note";

    /// <summary>"Recording. Release the mic to send to Ananya." (the hold, as on the chatVoice board).</summary>
    public static string HoldRecordingText(string? to) =>
        string.IsNullOrWhiteSpace(to) ? "Recording. Release the mic to send it." : $"Recording. Release the mic to send to {to.Trim()}.";

    /// <summary>L34: "Plays when Fatima’s PC is on" (the sender's PC is off; the play button rests).</summary>
    public static string PlaysWhenText(string? firstName) =>
        string.IsNullOrWhiteSpace(firstName) ? "Plays when the sender’s PC is on" : $"Plays when {firstName.Trim()}’s PC is on";

    /// <summary>The chat list and reply previews: "Voice note · 0:14".</summary>
    public static string PreviewText(double? seconds) => "Voice note · " + Clock(seconds ?? 0);

    // ---- Rules --------------------------------------------------------------------------------------------------------------

    /// <summary>A file the player shows: audio, with a length, and a voice note's file name (C46). Anything else stays a file card.</summary>
    public static bool IsVoiceNote(ChatFile? f) =>
        f is not null && string.Equals(f.Kind, ChatFile.AudioKind, StringComparison.OrdinalIgnoreCase) && f.DurationS is > 0
        && f.Size is >= 0 and <= MaxPlayBytes && Extensions.Contains(ChatFiles.Extension(f.Name));

    /// <summary>m:ss of a number of seconds (whole seconds, rounded down; never negative).</summary>
    public static string Clock(double seconds)
    {
        var s = double.IsFinite(seconds) && seconds > 0 ? (long)Math.Floor(seconds) : 0;
        return $"{s / 60}:{(s % 60).ToString("00", CultureInfo.InvariantCulture)}";
    }

    /// <summary>The player's time: "0:18" before it plays, "0:07 / 0:18" once started (chatVoice board).</summary>
    public static string PlayerTime(double position, double duration, bool started) =>
        started ? $"{Clock(position)} / {Clock(duration)}" : Clock(duration);

    /// <summary>The next speed (1 → 1.5 → 2 → 1); an unknown one goes back to 1.</summary>
    public static double NextSpeed(double speed)
    {
        for (var i = 0; i < Speeds.Count; i++)
        {
            if (Math.Abs(Speeds[i] - speed) < 0.001)
            {
                return Speeds[(i + 1) % Speeds.Count];
            }
        }
        return Speeds[0];
    }

    /// <summary>"1×", "1.5×", "2×" (the speed button on the WinChat board).</summary>
    public static string SpeedLabel(double speed) => speed.ToString("0.##", CultureInfo.InvariantCulture) + "×";

    /// <summary>The length sent with the registration: whole recording time in seconds (0.1 s), never above 2 minutes, at least 1.</summary>
    public static double Seconds(double ms) => Math.Max(1, Math.Min(MaxSeconds, Math.Round(Math.Max(0, ms) / 100.0) / 10.0));

    /// <summary>
    /// The mic was let go after <paramref name="heldMs"/>, slid <paramref name="slidLeftPx"/> to the left, with
    /// <paramref name="recordedMs"/> of sound. A short press is a click (keep going, L35); a hold sends unless slid away or too short.
    /// </summary>
    public static VoiceRelease OnRelease(double heldMs, double slidLeftPx, double recordedMs)
    {
        if (slidLeftPx >= CancelSlidePx)
        {
            return VoiceRelease.Cancel;
        }
        if (heldMs < HoldMs)
        {
            return VoiceRelease.Keep;
        }
        return recordedMs < MinMs ? VoiceRelease.TooShort : VoiceRelease.Send;
    }

    /// <summary>How far the hint has faded while sliding: 0…1 of the cancel distance.</summary>
    public static double SlideProgress(double slidLeftPx) => Math.Clamp(slidLeftPx / CancelSlidePx, 0, 1);

    /// <summary>
    /// The player's bars: <paramref name="n"/> heights 0.2…1, the same every time for one file (the web's <c>waveBars</c>, so a
    /// note looks the same on both). The server keeps no waveform, and fetching the sound only to draw it would wake the
    /// sender's PC for nothing.
    /// </summary>
    public static IReadOnlyList<double> WaveBars(string seed, int n = 36)
    {
        unchecked
        {
            var h = 2166136261u;
            foreach (var c in seed ?? "")
            {
                h = (h ^ c) * 16777619u;
            }
            var bars = new double[n];
            for (var i = 0; i < n; i++)
            {
                h = (h ^ (h >> 13)) * 1274126177u;
                var v = h % 1000 / 1000.0;
                bars[i] = Math.Floor((0.2 + 0.8 * v * v) * 100 + 0.5) / 100;
            }
            return bars;
        }
    }

    /// <summary>The recorder's live bars: the last <paramref name="n"/> levels (0…1), padded at the start with quiet ones.</summary>
    public static IReadOnlyList<double> LiveBars(IReadOnlyList<double> levels, int n = 24)
    {
        var tail = levels.Skip(Math.Max(0, levels.Count - n)).Select(v => Math.Clamp(double.IsFinite(v) ? v : 0, 0.08, 1)).ToList();
        return [.. Enumerable.Repeat(0.08, n - tail.Count), .. tail];
    }

    /// <summary>How many of <paramref name="n"/> bars are "played" at this point of the note.</summary>
    public static int PlayedBars(double position, double duration, int n) =>
        duration > 0 && position > 0 ? (int)Math.Clamp(Math.Round(position / duration * n, MidpointRounding.AwayFromZero), 0, n) : 0;

    /// <summary>Root-mean-square level of some 16-bit samples, scaled to 0…1 (speech sits around 0.2–0.6).</summary>
    public static double Level(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
        {
            return 0;
        }
        double sum = 0;
        foreach (var s in samples)
        {
            var v = s / 32768.0;
            sum += v * v;
        }
        return Math.Min(1, Math.Sqrt(sum / samples.Length) * 3);
    }
}
