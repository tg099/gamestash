using System.Globalization;

namespace Gamestash.Texts;

/// <summary>A notice as people read it.</summary>
public sealed record ServerText(string Title, string Message);

/// <summary>
/// Everything the server words itself (notifications, Home Assistant entity names), in German and
/// English. The web UI translates itself; these go out to phones and Home Assistant, so they follow the
/// instance's language (<see cref="ServerLanguage"/>). Numbers are formatted by hand: the image runs with
/// invariant globalization.
/// </summary>
public abstract class ServerTexts
{
    public static readonly ServerTexts German = new De();
    public static readonly ServerTexts English = new En();

    public static ServerTexts For(string? lang) => lang == "de" ? German : English;

    public abstract string Lang { get; }

    public abstract ServerText CacheFull(long freed, long used, long limit);
    public abstract ServerText CacheNotWritable(string detail);
    public abstract ServerText GameRequested(string user, string game, long size);
    public abstract ServerText RebuiltChunksRejected();
    public abstract ServerText JobDone(string title, bool update, long bytes, long failedFiles);
    public abstract ServerText JobFailed(string title, long files);
    public abstract ServerText NewVersion(string latest, string installed);
    public abstract ServerText ImportFinished(long bytes, long files, long skippedFiles);
    public abstract ServerText Test();

    /// <summary>Home Assistant: the device's model line and each entity's name (by entity id).</summary>
    public abstract string HaModel { get; }
    public abstract string HaName(string entityId);

    private static readonly NumberFormatInfo GermanNumbers = new() { NumberGroupSeparator = ".", NumberDecimalSeparator = "," };
    private static readonly NumberFormatInfo EnglishNumbers = new() { NumberGroupSeparator = ",", NumberDecimalSeparator = "." };

    private sealed class De : ServerTexts
    {
        public override string Lang => "de";

        public override ServerText CacheFull(long freed, long used, long limit) => new("Der Cache ist voll",
            $"Gamestash hat {CacheGb(freed)} GB Spieldaten gelöscht, die am längsten nicht gebraucht wurden, um Platz für Neues zu schaffen. Belegt sind {CacheGb(used)} von {CacheGb(limit)} GB.");

        public override ServerText CacheNotWritable(string detail) => new("Der Cache kann nichts speichern",
            $"Gamestash kann gerade keine Downloads im Cache ablegen ({detail}). Bis das wieder geht, laden die PCs direkt aus dem Internet. Prüf die Cache-Platte: Ist sie voll, schreibgeschützt oder nicht eingehängt?");

        public override ServerText GameRequested(string user, string game, long size) => new($"{user}: {game}",
            $"{user} möchte {game} im Cache haben ({(size / 1e9).ToString("F1", GermanNumbers)} GB).");

        public override ServerText RebuiltChunksRejected() => new("Steam lehnt vom PC kopierte Dateien ab",
            "Ein PC hat einen Block, den Gamestash aus den Spieldateien eines PCs zusammengesetzt hat, sofort noch einmal angefordert. Gamestash lädt ihn jetzt aus dem Internet. Prüf beim Spiel den Abschnitt „Vom PC kopieren“.");

        public override ServerText JobDone(string title, bool update, long bytes, long failedFiles) => new(
            update ? $"Update im Cache: {title}" : $"Im Cache: {title}",
            failedFiles > 0
                ? $"{title} liegt im Cache ({Size(bytes)}), {failedFiles} Dateien hat der Server nicht geliefert."
                : $"{title} liegt jetzt im Cache ({Size(bytes)}) und lädt in voller LAN-Geschwindigkeit.");

        public override ServerText JobFailed(string title, long files) => new($"Download fehlgeschlagen: {title}",
            $"Keine der {files} Dateien konnte geladen werden.");

        public override ServerText NewVersion(string latest, string installed) => new($"Gamestash {latest} ist verfügbar",
            $"Installiert ist {installed}. Aktualisiere den Container, um die neue Version zu bekommen.");

        public override ServerText ImportFinished(long bytes, long files, long skippedFiles) => new("LanCache übernommen",
            $"{Volume(bytes)} in {files.ToString("N0", GermanNumbers)} Dateien übernommen, ohne etwas neu zu laden. "
            + $"{skippedFiles.ToString("N0", GermanNumbers)} Dateien waren nicht verwendbar.");

        public override ServerText Test() => new("Gamestash: Testnachricht",
            "Wenn du das liest, kommen die Benachrichtigungen von Gamestash an. Alles bereit.");

        public override string HaModel => "Spiele-Cache";

        public override string HaName(string entityId) => entityId switch
        {
            "cache_used" => "Cache belegt",
            "cache_used_percent" => "Cache-Füllstand",
            "today_from_cache" => "Heute aus dem Cache",
            "today_from_internet" => "Heute aus dem Internet",
            "saved_time" => "Gesparte Wartezeit",
            "speed_from_cache" => "Geschwindigkeit aus dem Cache",
            "speed_from_internet" => "Geschwindigkeit aus dem Internet",
            "line_speed" => "Internetleitung",
            "active_downloads" => "Laufende Downloads",
            "update_available" => "Neue Version verfügbar",
            "game_mode" => "Spielmodus",
            _ => entityId,
        };

        private static string CacheGb(double bytes) => (bytes / 1e9).ToString(bytes < 1e11 ? "0.0" : "0", GermanNumbers);

        private static string Size(long bytes) =>
            bytes >= 1e9 ? $"{(bytes / 1e9).ToString("0.0", GermanNumbers)} GB" : $"{Math.Max(1, bytes / 1_000_000)} MB";

        private static string Volume(long bytes) =>
            bytes >= 1e12 ? (bytes / 1e12).ToString("0.00", GermanNumbers) + " TB" : (bytes / 1e9).ToString("0.0", GermanNumbers) + " GB";
    }

    private sealed class En : ServerTexts
    {
        public override string Lang => "en";

        public override ServerText CacheFull(long freed, long used, long limit) => new("The cache is full",
            $"Gamestash deleted {CacheGb(freed)} GB of game data that went unused the longest, to make room for new downloads. {CacheGb(used)} of {CacheGb(limit)} GB are in use.");

        public override ServerText CacheNotWritable(string detail) => new("The cache can't store anything",
            $"Gamestash can't put downloads into the cache right now ({detail}). Until it can, PCs download straight from the internet. Check the cache disk: is it full, read-only or not mounted?");

        public override ServerText GameRequested(string user, string game, long size) => new($"{user}: {game}",
            $"{user} would like {game} in the cache ({(size / 1e9).ToString("F1", EnglishNumbers)} GB).");

        public override ServerText RebuiltChunksRejected() => new("Steam rejects chunks copied from a PC",
            "A PC asked again right away for a chunk Gamestash had rebuilt from a PC's game files. Gamestash now downloads it from the internet. Check “Copy from a PC” on the game's page.");

        public override ServerText JobDone(string title, bool update, long bytes, long failedFiles) => new(
            update ? $"Update cached: {title}" : $"Cached: {title}",
            failedFiles > 0
                ? $"{title} is in the cache ({Size(bytes)}); the server didn't deliver {failedFiles} files."
                : $"{title} is in the cache now ({Size(bytes)}) and downloads at full LAN speed.");

        public override ServerText JobFailed(string title, long files) => new($"Download failed: {title}",
            $"None of the {files} files could be downloaded.");

        public override ServerText NewVersion(string latest, string installed) => new($"Gamestash {latest} is available",
            $"{installed} is installed. Update the container to get the new version.");

        public override ServerText ImportFinished(long bytes, long files, long skippedFiles) => new("LanCache imported",
            $"Imported {Volume(bytes)} in {files.ToString("N0", EnglishNumbers)} files without downloading anything again. "
            + $"{skippedFiles.ToString("N0", EnglishNumbers)} files couldn't be used.");

        public override ServerText Test() => new("Gamestash: test message",
            "If you can read this, notifications from Gamestash arrive. All set.");

        public override string HaModel => "Game cache";

        public override string HaName(string entityId) => entityId switch
        {
            "cache_used" => "Cache used",
            "cache_used_percent" => "Cache fill level",
            "today_from_cache" => "Today from the cache",
            "today_from_internet" => "Today from the internet",
            "saved_time" => "Waiting time saved",
            "speed_from_cache" => "Speed from the cache",
            "speed_from_internet" => "Speed from the internet",
            "line_speed" => "Internet connection",
            "active_downloads" => "Active downloads",
            "update_available" => "New version available",
            "game_mode" => "Game mode",
            _ => entityId,
        };

        private static string CacheGb(double bytes) => (bytes / 1e9).ToString(bytes < 1e11 ? "0.0" : "0", EnglishNumbers);

        private static string Size(long bytes) =>
            bytes >= 1e9 ? $"{(bytes / 1e9).ToString("0.0", EnglishNumbers)} GB" : $"{Math.Max(1, bytes / 1_000_000)} MB";

        private static string Volume(long bytes) =>
            bytes >= 1e12 ? (bytes / 1e12).ToString("0.00", EnglishNumbers) + " TB" : (bytes / 1e9).ToString("0.0", EnglishNumbers) + " GB";
    }
}
