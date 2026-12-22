using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Ghostclip.Core;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Ghostclip.Host.Library;

/// <summary>
/// Answers the page's requests (<see cref="LibraryRequest"/>) with events
/// (<see cref="LibraryEvent"/>). Every action on a file first checks that the
/// file is inside the clips folder: the page only ever names clips.
/// </summary>
internal sealed class LibraryBridge : IDisposable
{
    private readonly LibraryWindow _window;
    private readonly ILogger _log;
    private readonly ClipTools _tools;
    private readonly ClipMetaService _meta;
    private IReadOnlyList<SelfTestStep>? _selfTest;
    private IReadOnlyList<SelfTestStep>? _selfTestDone;
    private readonly SettingsService _settings;
    private readonly StatusWatcher _status;
    private readonly CostWatcher _cost;
    private readonly CancellationTokenSource _closing = new();
    private readonly System.Windows.Forms.Timer _changed = new() { Interval = 500 };
    private readonly System.Windows.Forms.Timer _configChanged = new() { Interval = 300 };
    private readonly FileSystemWatcher? _configWatcher;
    private readonly GhostclipPaths _paths;
    private GhostclipConfig _config;
    // FFmpeg runs for trims, compressions and probes; closing the window stops them and waits for that.
    private readonly HashSet<Task> _work = [];
    // Trims and compressions you started: closing the window asks first while one runs.
    private int _jobs;
    private FileSystemWatcher? _watcher;
    private string? _rootError;
    private bool _listed;

    public LibraryBridge(LibraryWindow window, GhostclipPaths paths, GhostclipConfig config, ILogger log)
    {
        _window = window;
        _log = log;
        _paths = paths;
        _config = config;
        Root = config.ResolvedClipsFolder;
        _tools = new ClipTools(paths, () => _config, log);
        _meta = new ClipMetaService(paths, _tools, log);
        _status = new StatusWatcher(window, paths);
        _cost = new CostWatcher(window, () => _paths.BufferDirFor(_config), () => _tools.Ffmpeg());
        _settings = new SettingsService(window, paths, () => _config, () => Root, OnSettingsSaved, _status);
        window.Deactivate += (_, _) => _settings.WindowDeactivated();
        Directory.CreateDirectory(ThumbsDir);

        // Folder changes arrive in bursts (a save is create, then rename); one "changed" per quiet half second.
        _changed.Tick += (_, _) =>
        {
            _changed.Stop();
            _window.Post(new LibraryEvent("changed"));
        };
        UseRoot();

        // A hand edit or the tray's own defaults: this window follows config.json like the tray does.
        _configChanged.Tick += (_, _) => OnConfigFileChanged();
        try
        {
            _configWatcher = new FileSystemWatcher(paths.DataDir, Path.GetFileName(paths.ConfigFile))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _configWatcher.Changed += OnConfigEvent;
            _configWatcher.Created += OnConfigEvent;
            _configWatcher.Renamed += OnConfigEvent;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            _log.Warning("Not watching config.json: {Error}", ex.Message);
        }
    }

    public string Root { get; private set; }

    public bool RootAvailable { get; private set; }

    public string ThumbsDir => _meta.ThumbsDir;

    public bool HasRunningJobs => Volatile.Read(ref _jobs) > 0;

    /// <summary>A clip (or <see cref="LibraryProgram.SettingsArgument"/>) to show once the page has its list.</summary>
    public string? PendingClip { get; set; }

    public void Open(string? clip)
    {
        if (clip is null) return;
        if (_listed) PostOpen(clip);
        else PendingClip = clip;
    }

    private void PostOpen(string clip) =>
        _window.Post(clip == LibraryProgram.SettingsArgument ? new LibraryEvent("showSettings") : new LibraryEvent("open", Path: clip));

    public void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // Only the app's own page; anything else the WebView might show gets no access to clips.
        if (!LibraryOrigin.IsApp(e.Source)) return;
        LibraryRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(e.TryGetWebMessageAsString(), LibraryJson.Default.LibraryRequest);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            _log.Warning("Ignoring a malformed library message: {Error}", ex.Message);
            return;
        }
        if (request is not null) _ = HandleAsync(request);
    }

    private async Task HandleAsync(LibraryRequest r)
    {
        try
        {
            if (SettingsService.Handles(r.Type))
            {
                await _settings.HandleAsync(r).ConfigureAwait(true);
                return;
            }
            if (r.Type == "status")
            {
                _status.Push(always: true);
                return;
            }
            if (r.Type == "list")
            {
                await ListAsync().ConfigureAwait(true);
                return;
            }
            if (r.Type == "update")
            {
                // The tray applies it: it owns the recorder and must stop it cleanly first. The installer closes this window.
                if (EventWaitHandle.TryOpenExisting(Program.UpdateEventName, out var update))
                {
                    using (update) update.Set();
                }
                else
                {
                    _window.Post(new LibraryEvent("error", Op: r.Type,
                        Message: L("Ghostclip isn't running in the tray, so there is nothing to update from.", "O Ghostclip não está rodando na bandeja, então não há de onde atualizar.", "Ghostclip no se está ejecutando en la bandeja, así que no hay desde dónde actualizar.")));
                }
                return;
            }
            if (r.Type == "releaseNotes")
            {
                // Only a version number goes into the address: the page never chooses where the browser goes.
                if (r.Name is { } version && Version.TryParse(version, out _))
                {
                    Process.Start(new ProcessStartInfo($"{UpdateService.RepositoryUrl}/releases/tag/v{version}") { UseShellExecute = true });
                }
                return;
            }
            if (r.Type == "selfTest")
            {
                // A second press while it runs: the page is already showing this one.
                if (_selfTest is not null) return;
                _selfTest = [];
                // The panel opens right away, before the first step has anything to say.
                _window.Post(new LibraryEvent("selfTest", Steps: []));
                try
                {
                    var run = new SelfTest(_paths, _config, _tools);
                    _selfTest = await Job(run.RunAsync(steps => _window.Post(new LibraryEvent("selfTest", Steps: [.. steps])), _closing.Token)).ConfigureAwait(true);
                    _selfTestDone = _selfTest;
                    _window.Post(new LibraryEvent("selfTest", Steps: [.. _selfTest], Message: "done"));
                }
                finally
                {
                    _selfTest = null;
                }
                return;
            }
            if (r.Type == "selfTestCopy")
            {
                var steps = _selfTestDone ?? [];
                var details = await Task.Run(() => Diagnostics.Collect(_paths, _config, _log)).ConfigureAwait(true);
                Clipboard.SetText(SelfTestReport.Format(steps) + Environment.NewLine + details);
                _window.Post(new LibraryEvent("done", Op: "diagnostics"));
                return;
            }
            if (r.Type == "diagnostics")
            {
                var text = await Task.Run(() => Diagnostics.Collect(_paths, _config, _log)).ConfigureAwait(true);
                Clipboard.SetText(text);
                _window.Post(new LibraryEvent("done", Op: r.Type));
                return;
            }
            if (r.Type == "openFolder")
            {
                Process.Start(new ProcessStartInfo(Root) { UseShellExecute = true });
                return;
            }
            if (r.Type is "favoriteMany" or "deleteMany" or "joinClips" or "moveGame")
            {
                // One write, and one question from Windows, for the whole selection. A path outside the clips folder
                // is ignored, as the page never sends one.
                var selection = (r.Paths ?? []).Where(p => RootAvailable && ClipLibrary.IsInside(Root, p)).ToList();
                if (r.Type == "favoriteMany")
                {
                    LibraryStore.Update(_paths.LibraryFile, s =>
                    {
                        foreach (var p in selection) s.SetFavorite(p, r.Favorite);
                    });
                    await ListAsync().ConfigureAwait(true);
                    return;
                }
                if (r.Type == "joinClips")
                {
                    var joined = await Job(_tools.JoinAsync(selection, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Output: joined));
                    return;
                }
                // A track being taken out for the player, or a waveform being read, holds the file open.
                if (r.Type is "deleteMany" or "moveGame") await _meta.LetGoAsync(selection).ConfigureAwait(true);
                if (r.Type == "moveGame")
                {
                    MoveToGame(selection, r.Name);
                    await ListAsync().ConfigureAwait(true);
                    return;
                }
                var kept = RecycleBin.SendAll(selection, _window.Handle);
                var moved = selection.Except(kept).ToList();
                // In the Recycle Bin already: a favorites file that can't be written mustn't report them as kept.
                UpdateLibraryQuietly(s =>
                {
                    foreach (var p in moved) s.Forget(p);
                });
                _window.Post(new LibraryEvent("done", Op: r.Type, Moved: moved.Count, Kept: kept.Count));
                return;
            }
            if (r.Path is not { } path || !RootAvailable || !ClipLibrary.IsInside(Root, path))
            {
                _window.Post(new LibraryEvent("error", Op: r.Type, Path: r.Path,
                    Message: L("That file isn't in your clips folder.", "Esse arquivo não está na sua pasta de clipes.", "Ese archivo no está en tu carpeta de clips.")));
                return;
            }

            switch (r.Type)
            {
                case "meta" when ClipLibrary.IsImage(path):
                    // A screenshot is its own thumbnail and has nothing to probe.
                    break;
                case "cover":
                    // The picture first: if it can't be made, the card keeps the one it has.
                    var (_, cover) = await Track(_meta.GetAsync(path, _closing.Token, r.Start)).ConfigureAwait(true);
                    if (cover is null)
                    {
                        throw new InvalidOperationException(L("Couldn't make a picture from that moment.", "Não foi possível fazer uma imagem desse momento.", "No se pudo hacer una imagen de ese momento."));
                    }
                    LibraryStore.Update(_paths.LibraryFile, s => s.SetCover(path, r.Start));
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Thumb: $"https://{LibraryWindow.CacheHost}/{Path.GetFileName(cover)}"));
                    break;
                case "meta":
                    // In two goes when it isn't known yet: enough to trim it, and then the waveform. Progress brings the
                    // first back to this thread, before the second.
                    var early = new Progress<(ClipMeta Meta, string? ThumbFile)>(e => PostMeta(path, e.Meta, e.ThumbFile, partial: true));
                    var (meta, thumb) = await Track(_meta.GetAsync(path, _closing.Token, LibraryStore.Read(_paths.LibraryFile).CoverFor(path), early)).ConfigureAwait(true);
                    PostMeta(path, meta, thumb, partial: false);
                    break;
                case "tracks":
                    // The player plays the first track; the others come apart to play beside it, in their order.
                    var trackMeta = await Track(_meta.OutlineAsync(path, _closing.Token)).ConfigureAwait(true);
                    var trackUrls = new List<string>();
                    for (var t = 1; t < trackMeta.AudioTracks; t++)
                    {
                        var trackFile = await Track(_meta.TrackFileAsync(path, t, _closing.Token)).ConfigureAwait(true);
                        trackUrls.Add($"https://{LibraryWindow.CacheHost}/{Path.GetFileName(trackFile)}");
                    }
                    _window.Post(new LibraryEvent("tracks", Path: path, TrackUrls: trackUrls));
                    break;
                case "trim":
                    var trimmed = await Job(_tools.TrimAsync(path, r.Start, r.End, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: trimmed));
                    break;
                case "compress":
                    var (compressed, bytes) = await Job(_tools.CompressAsync(path, r.Tracks, r.Volumes, r.Denoise, r.Fade, r.Level, r.Start, r.End, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: compressed,
                        Message: string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024:0.0} MB")));
                    break;
                case "vertical":
                    var vertical = await Job(_tools.VerticalAsync(path, r.Tracks, r.Volumes, r.CropAt, r.Denoise, r.Fade, r.Level, r.Start, r.End, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: vertical));
                    break;
                case "sendToDiscord":
                    var sentCopy = await Job(_tools.SendToDiscordAsync(path, r.Tracks, r.Volumes, r.Denoise, r.Fade, r.Level, r.Start, r.End, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: sentCopy));
                    break;
                case "bookmarkClips":
                    if (!LibraryStore.TryRead(_paths.LibraryFile, out var marked))
                    {
                        throw new InvalidOperationException(L("The file that keeps the bookmarks can't be read.", "O arquivo dos marcadores não pode ser lido.", "No se puede leer el archivo de los marcadores."));
                    }
                    var sessionMeta = await Track(_meta.OutlineAsync(path, _closing.Token)).ConfigureAwait(true);
                    var cuts = await Job(_tools.BookmarkClipsAsync(path, marked.BookmarksFor(path), sessionMeta, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: cuts[0],
                        Message: cuts.Count.ToString(CultureInfo.InvariantCulture)));
                    break;
                case "mute":
                    var muted = await Job(_tools.MutePartAsync(path, r.Start, r.End, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: muted));
                    break;
                case "cutOut":
                    var cutMeta = await Track(_meta.OutlineAsync(path, _closing.Token)).ConfigureAwait(true);
                    var cutOut = await Job(_tools.CutOutAsync(path, r.Start, r.End, cutMeta.Duration, cutMeta.Keyframes, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: cutOut));
                    break;
                case "audio":
                    var audio = await Job(_tools.AudioOnlyAsync(path, r.Start, r.End, r.Tracks, r.Volumes, r.Denoise, r.Level, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: audio));
                    break;
                case "frame":
                    var frame = await Job(_tools.FrameAsync(path, r.Start, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: frame));
                    break;
                case "slow":
                    // The player's speed when it's slowed down; half otherwise.
                    var slow = await Job(_tools.SlowMotionAsync(path, r.Start, r.End, r.Speed is >= 0.25 and < 1 ? r.Speed : 0.5,
                        r.Tracks, r.Volumes, r.Denoise, r.Level, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: slow));
                    break;
                case "fast":
                    // The player's speed when it's sped up; twice otherwise.
                    var fast = await Job(_tools.FastForwardAsync(path, r.Start, r.End, r.Speed is > 1 and <= 4 ? r.Speed : 2,
                        r.Tracks, r.Volumes, r.Denoise, r.Level, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: fast));
                    break;
                case "gif":
                    var (gif, gifBytes) = await Job(_tools.GifAsync(path, r.Start, r.End, _closing.Token)).ConfigureAwait(true);
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: gif,
                        Message: string.Create(CultureInfo.InvariantCulture, $"{gifBytes / 1024.0 / 1024:0.0} MB")));
                    break;
                case "copyTrim":
                    // The clipboard takes files, so the cut is saved like any trim. Back on this thread for the clipboard.
                    var cut = await Job(_tools.TrimAsync(path, r.Start, r.End, _closing.Token)).ConfigureAwait(true);
                    Clipboard.SetFileDropList(new StringCollection { cut });
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: cut));
                    break;
                case "copy":
                    Clipboard.SetFileDropList(new StringCollection { path });
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path));
                    break;
                case "reveal":
                    Process.Start("explorer.exe", $"/select,\"{path}\"");
                    break;
                case "tracksStop":
                    // The player left the clip before its tracks were ready.
                    await _meta.StopTracksAsync(path).ConfigureAwait(true);
                    break;
                case "delete":
                    await _meta.LetGoAsync([path]).ConfigureAwait(true);
                    RecycleBin.Send(path, _window.Handle);
                    // In the Recycle Bin already: a favorites file that can't be written mustn't report it as kept.
                    UpdateLibraryQuietly(s => s.Forget(path));
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path));
                    break;
                case "tags":
                    LibraryStore.Update(_paths.LibraryFile, s => s.SetTags(path, r.Tags ?? []));
                    await ListAsync().ConfigureAwait(true);
                    break;
                case "favorite":
                    LibraryStore.Update(_paths.LibraryFile, s => s.SetFavorite(path, r.Favorite));
                    await ListAsync().ConfigureAwait(true);
                    break;
                case "rename":
                    await _meta.LetGoAsync([path]).ConfigureAwait(true);
                    // Same folder, same extension: only the name people see changes.
                    var renamed = ClipNaming.RenamedPath(path, r.Name ?? "", File.Exists);
                    if (renamed is not null)
                    {
                        File.Move(path, renamed);
                        UpdateLibraryQuietly(s => s.Move(path, renamed));
                    }
                    _window.Post(new LibraryEvent("done", Op: r.Type, Path: path, Output: renamed ?? path));
                    await ListAsync().ConfigureAwait(true);
                    break;
                default:
                    _log.Warning("Unknown library request {Type}", r.Type);
                    break;
            }
        }
        // The page waits for an answer to every action (its buttons stay busy until then), so
        // whatever goes wrong here goes back to it as a message.
        catch (Exception ex)
        {
            if (_closing.IsCancellationRequested) return;
            _log.Warning("Library {Op} failed for {Path}: {Error}", r.Type, r.Path, ex.Message);
            _window.Post(new LibraryEvent("error", Op: r.Type, Path: r.Path, Message: ex.Message));
        }
    }

    private void PostMeta(string path, ClipMeta meta, string? thumb, bool partial) =>
        _window.Post(new LibraryEvent("meta", Path: path, Meta: meta, Partial: partial ? true : null,
            Thumb: thumb is null ? null : $"https://{LibraryWindow.CacheHost}/{Path.GetFileName(thumb)}"));

    // Into another game's folder, for when the wrong game was in front at the save. One open in another program
    // stays where it is and is counted as such. A folder left empty stays too: a save may be on its way into it,
    // and the library lists games by their clips, not by their folders.
    private void MoveToGame(IReadOnlyList<string> selection, string? game)
    {
        var moves = new List<(string From, string To)>();
        var kept = 0;
        foreach (var from in selection)
        {
            var to = ClipNaming.MovedPath(Root, from, game, p => File.Exists(p) || Directory.Exists(p));
            if (to is null) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
                moves.Add((from, to));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warning("Couldn't move {Path} to another game: {Error}", from, ex.Message);
                kept++;
            }
        }
        UpdateLibraryQuietly(s =>
        {
            foreach (var (from, to) in moves) s.Move(from, to);
        });
        _window.Post(new LibraryEvent("done", Op: "moveGame", Moved: moves.Count, Kept: kept, Output: moves.Count > 0 ? moves[0].To : null));
    }

    private Task<T> Track<T>(Task<T> task)
    {
        lock (_work) _work.Add(task);
        _ = task.ContinueWith(t => { lock (_work) _work.Remove(t); }, TaskScheduler.Default);
        return task;
    }

    private async Task<T> Job<T>(Task<T> task)
    {
        Interlocked.Increment(ref _jobs);
        try
        {
            return await Track(task).ConfigureAwait(true);
        }
        finally
        {
            Interlocked.Decrement(ref _jobs);
        }
    }

    // For changes that follow one already made to the file itself (deleted, renamed): the file's change stands
    // either way, so a busy or unreadable library.json is logged rather than reported as a failure.
    private void UpdateLibraryQuietly(Action<LibraryState> change)
    {
        try
        {
            LibraryStore.Update(_paths.LibraryFile, change);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning("Could not update the library file: {Error}", ex.Message);
        }
    }

    private async Task ListAsync()
    {
        if (RootAvailable)
        {
            var root = Root;
            var library = _paths.LibraryFile;
            var clips = await Task.Run(() =>
            {
                var state = LibraryStore.Read(library);
                var scan = ClipLibrary.Scan(root);
                // A copy leads back to its clip only while that clip is listed too.
                var listed = scan.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return scan.Select(c => ClipDto.From(c, state, ClipLibrary.SourceOf(c.Path, listed.Contains))).ToList();
            }).ConfigureAwait(true);
            _window.Post(new LibraryEvent("clips", Clips: clips, Root: root, HotkeyLabels: SaveHotkeyLabel(), CanSendToDiscord: DiscordWebhook.IsValid(_config.DiscordWebhook)));
        }
        else
        {
            _window.Post(new LibraryEvent("clips", Clips: [], Root: Root, HotkeyLabels: SaveHotkeyLabel(), CanSendToDiscord: DiscordWebhook.IsValid(_config.DiscordWebhook)));
            _window.Post(new LibraryEvent("error", Op: "list",
                Message: L($"Your clips folder isn't available: {_rootError}", $"Sua pasta de clipes não está disponível: {_rootError}", $"Tu carpeta de clips no está disponible: {_rootError}")));
        }
        if (!_listed) _status.Push(always: true);
        _listed = true;
        if (PendingClip is { } pending)
        {
            PendingClip = null;
            PostOpen(pending);
        }
    }

    // For the empty library's "Press Alt+F10 in a game": the key people actually set.
    private Dictionary<string, string> SaveHotkeyLabel() => new() { ["hotkey"] = KeyLabels.Describe(_config.Hotkey) };

    // A new clips folder or language from the settings page shows up in this window right away.
    private void OnSettingsSaved(GhostclipConfig config)
    {
        var root = config.ResolvedClipsFolder;
        _config = config;
        var language = UiText.Code;
        UiText.Use(config.Language);
        if (UiText.Code != language) _window.Post(new LibraryEvent("language", Language: UiText.Code));
        if (string.Equals(Path.GetFullPath(root), Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase)) return;
        Root = root;
        UseRoot();
        _window.MapClips();
        _window.Post(new LibraryEvent("changed"));
    }

    // An unplugged drive or a folder without permission: the library shows it empty and says why.
    private void UseRoot()
    {
        _watcher?.Dispose();
        _watcher = null;
        RootAvailable = ClipLibrary.TryPrepare(Root, out _rootError);
        if (!RootAvailable) return;
        // Leftovers of work that was cut off, and thumbnails of clips long gone; only while the library is open.
        var root = Root;
        var thumbs = ThumbsDir;
        _ = Task.Run(() =>
        {
            // The cache first: it is local, and done before the page asks for thumbnails.
            try
            {
                var pruned = ClipMedia.PruneCache(thumbs, TimeSpan.FromDays(90), DateTime.UtcNow);
                if (pruned > 0) _log.Information("Removed {Count} unused cache files", pruned);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warning("Could not clean the thumbnail cache: {Error}", ex.Message);
            }
            try
            {
                var parts = PartFile.CleanAbandoned(root, TimeSpan.FromDays(1), DateTime.UtcNow);
                if (parts > 0) _log.Information("Removed {Count} abandoned .part files in {Root}", parts, root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warning("Could not clean leftovers in {Root}: {Error}", root, ex.Message);
            }
        });
        try
        {
            _watcher = new FileSystemWatcher(Root) { IncludeSubdirectories = true };
            // Clips and pictures.
            foreach (var filter in new[] { "*.mp4", "*.jpg", "*.png", "*.gif" }) _watcher.Filters.Add(filter);
            _watcher.EnableRaisingEvents = true;
            _watcher.Created += OnFolderChanged;
            _watcher.Deleted += OnFolderChanged;
            _watcher.Renamed += OnFolderChanged;
            // Too many changes at once overflow the watcher; a fresh list catches up.
            _watcher.Error += (_, _) => OnFolderChanged(this, new FileSystemEventArgs(WatcherChangeTypes.All, Root, null));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            // Without a watcher the list just doesn't refresh by itself.
            _log.Warning("Not watching {Root}: {Error}", Root, ex.Message);
        }
    }

    private void OnConfigEvent(object sender, FileSystemEventArgs e)
    {
        if (_window.IsDisposed || !_window.IsHandleCreated) return;
        _window.BeginInvoke(() =>
        {
            _configChanged.Stop();
            _configChanged.Start();
        });
    }

    private void OnConfigFileChanged()
    {
        _configChanged.Stop();
        // A file caught mid-write or half-edited is left for the next change; the settings page says so if opened.
        if (!ConfigStore.TryRead(_paths.ConfigFile, out var config, out _)) return;
        OnSettingsSaved(config!);
        _window.Post(new LibraryEvent("settingsChanged"));
    }

    private void OnFolderChanged(object sender, FileSystemEventArgs e)
    {
        if (_window.IsDisposed || !_window.IsHandleCreated) return;
        _window.BeginInvoke(() =>
        {
            _changed.Stop();
            _changed.Start();
        });
    }

    public void Dispose()
    {
        _closing.Cancel();
        // The cancelled FFmpeg runs are killed and their .part files deleted off the UI thread; give them a moment.
        Task[] running;
        lock (_work) running = [.. _work];
        try { Task.WaitAll(running, TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        _watcher?.Dispose();
        _cost.Dispose();
        _configWatcher?.Dispose();
        _configChanged.Dispose();
        _status.Dispose();
        _changed.Dispose();
        _closing.Dispose();
    }
}
