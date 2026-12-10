using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace LumenPlayer;

public partial class MainWindow
{
    private readonly SemaphoreSlim _importGate = new(1);
    private readonly CancellationTokenSource _importLifetime = new();
    private int _manualPlaybackVersion;
    private readonly PlaybackQueue<QueueEntry> _queue = new();
    private LibVLC? _engine;
    private MediaPlayer? _player;
    private Media? _media;
    private QueueEntry? _current => _queue.Current;
    private bool _requestedPlayback => _queue.Request is not null;
    private bool _syncSeekBar;
    private bool _draggingSeek;
    private bool _videoVisible;
    private bool _openingVideo;
    private bool _streamSettingsApplied;
    private bool _preferHardwareDecoding;
    private long _elapsedSecond = -1;
    private long _durationSecond = -1;
    private long _videoStartupDeadline;
    private VLCState _lastState = VLCState.NothingSpecial;
    private static readonly TimeSpan OpeningInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan PlayingInterval = TimeSpan.FromMilliseconds(150);
    private bool _initializing;
    private QueueEntry? _pendingStart;


    private async Task<bool> InitializePlayback()
    {
        try
        {
            var options = PlaybackEngineOptions();
            var (engine, player) = await Task.Run(() =>
            {
                Core.Initialize();
                var engine = new LibVLC([.. options, "--equalizer-2pass"]);
                try
                {
                    return (engine, new MediaPlayer(engine) { EnableKeyInput = false, EnableMouseInput = false });
                }
                catch
                {
                    engine.Dispose();
                    throw;
                }
            });
            if (_importLifetime.IsCancellationRequested)
            {
                player.Dispose();
                engine.Dispose();
                return false;
            }
            _engine = engine;
            _player = player;
            Video.MediaPlayer = _player;
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError(ex.ToString());
            if (_importLifetime.IsCancellationRequested)
                return false;
            DisposePlayback();
            SetPlaceholder("Motor de reproducción no disponible", "Abre Pulso desde su carpeta completa.", allowAction: false);
            SetStatus("No se pudo iniciar LibVLC.", error: true);
            return false;
        }
    }

    private void CancelPlaybackRequest()
    {
        DetachPlaybackEvents();
        if (_current is { } entry)
            entry.PlaybackLabel = null;
        _queue.Stop();
        _clock.Stop();
        _captionClock.Stop();
    }

    private void DetachPlaybackEvents()
    {
        if (_player is not null && _queue.Request is { } request)
        {
            _player.Playing -= request.OnPlaying;
            _player.EncounteredError -= request.OnError;
        }
    }

    private void DisposePlayback()
    {
        CancelPlaybackRequest();
        ClearSrtSelection();
        ReleaseMedia();
        Video.MediaPlayer = null;
        _player?.Dispose();
        _engine?.Dispose();
        _player = null;
        _engine = null;
    }

    private void ReleaseMedia()
    {
        if (_media is null)
            return;
        _player?.Stop();
        if (_player is not null)
            _player.Media = null;
        _media.Dispose();
        _media = null;
    }

    private void OnAdd(object sender, RoutedEventArgs e) => OpenFiles(play: false);

    private void OnHero(object sender, RoutedEventArgs e)
    {
        if (_current is not null && !_requestedPlayback)
            PlayPause();
        else
            OpenFiles(play: true);
    }

    private void OpenFiles(bool play)
    {
        var picker = new OpenFileDialog
        {
            Title = play ? "Abrir archivos" : "Agregar archivos a la cola",
            Filter = MediaImport.MediaFilter,
            Multiselect = true
        };
        if (picker.ShowDialog(this) == true)
            _ = AddPaths(picker.FileNames, play);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            _ = AddPaths(paths, play: !ReferenceEquals(sender, QueuePanel));
        e.Handled = true;
    }

    private void OnAddFolder(object sender, RoutedEventArgs e) => AddFolder();

    private void AddFolder()
    {
        var picker = new OpenFolderDialog { Title = "Agregar carpeta a la cola" };
        if (picker.ShowDialog(this) == true)
        {
            ShowSidePanel(QueueTab);
            _ = AddPaths([picker.FolderName], play: false);
        }
    }

    private async Task AddPaths(string[] paths, bool play)
    {
        var token = _importLifetime.Token;
        // Serialize drops, but never override a playback choice made while reading a folder.
        var version = _manualPlaybackVersion;
        await _importGate.WaitAsync();
        try
        {
            if (token.IsCancellationRequested)
                return;
            if (play && _ready && version == _manualPlaybackVersion && paths.Length == 1
                && MediaImport.ReadSingleLocalFile(paths[0]) is { } file)
            {
                var entry = new QueueEntry(file);
                QueueSearch.Clear();
                _queue.Append([entry]);
                PlayItem(entry, manual: false);
                return;
            }

            var target = _current;
            QueueCount.Text = "Leyendo…";
            var (batch, entries) = await Task.Run(() =>
            {
                var import = MediaImport.Read(paths, token);
                return (import, import.Entries.ConvertAll(item => new QueueEntry(item)));
            }, token);
            token.ThrowIfCancellationRequested();
            if (batch.Entries.Count == 0)
            {
                if (batch.StandaloneSubtitles.Count == 0)
                    SetStatus("No se encontraron archivos de audio o video accesibles.", error: true);
                else if (ReferenceEquals(target, _current))
                    AttachSubtitles(batch.StandaloneSubtitles);
                else
                    SetStatus("Cambió el archivo activo. Vuelve a cargar los subtítulos.", error: true);
                return;
            }

            QueueSearch.Clear();
            _queue.Append(entries);
            if (play && version == _manualPlaybackVersion && !token.IsCancellationRequested)
            {
                PlayItem(entries[0], manual: false);
            }
            else if (!token.IsCancellationRequested)
            {
                QueueList.SelectedItem = entries[0];
                QueueList.ScrollIntoView(entries[0]);
                var added = entries.Count == 1 ? "Se agregó 1 archivo" : $"Se agregaron {entries.Count} archivos";
                SetStatus(batch.Unavailable == 0 ? added + " a la cola."
                    : $"{added}. Rutas no disponibles: {batch.Unavailable}.", activity: "Queue");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError(ex.ToString());
            SetStatus("No se pudo completar la apertura de los archivos.", error: true);
        }
        finally
        {
            if (!token.IsCancellationRequested)
                UpdateQueue();
            _importGate.Release();
        }
    }

    private void CancelPendingStart()
    {
        _pendingStart = null;
        OpeningProgress.Visibility = Visibility.Collapsed;
        StopButton.IsEnabled = false;
        SetPlaceholder("Arrastra un archivo aquí", "Reproduce video o audio desde tu equipo.", allowAction: true);
        SetStatus("Detenido");
    }

    private void PlayItem(QueueEntry entry, bool manual = true)
    {
        if (manual)
            _manualPlaybackVersion++;
        if (_initializing)
        {
            // The UI stays usable while LibVLC discovers its plug-ins. Only the last choice wins.
            _pendingStart = entry;
            QueueList.SelectedItem = entry;
            SetPlaceholder("Preparando reproducción…", entry.Title, allowAction: false);
            SetStatus("Iniciando motor de reproducción…");
            OpeningProgress.Visibility = Visibility.Visible;
            StopButton.IsEnabled = true;
            return;
        }
        if (_engine is null || _player is null)
            return;
        SavePlaybackBookmark();
        CancelPlaybackRequest();
        ClearSrtSelection();
        ResetLiveWindow();
        _previousSubtitleTrack = null;
        ReleaseMedia();

        FlushSubtitleAppearance();
        var request = _queue.Begin(entry);
        if (!Filtering || QueueList.Items.Contains(entry))
        {
            QueueList.SelectedItem = entry;
            if (_panelVisible && QueueTab.IsChecked == true)
                QueueList.ScrollIntoView(entry);
        }
        NowPlaying.Text = entry.Title;
        NowPlaying.ToolTip = entry.Location;
        Title = entry.Title + " · Pulso";
        _streamSettingsApplied = false;
        _lastState = VLCState.NothingSpecial;
        PrepareSubtitleSync(entry);
        PreparePlaybackBookmark(entry);
        LoadSubtitleAppearance();
        SetVideoVisible(false, opening: true);
        SetPlaceholder("Abriendo archivo…", entry.Title, allowAction: false);
        SetStatus("Cargando…");
        SyncSeek(0, 0, false);
        UpdateQueue();

        if (!File.Exists(entry.Location))
        {
            PlaybackFailed("El archivo ya no está en esa ubicación.");
            return;
        }

        _media = new Media(_engine, entry.Location, FromType.FromPath);
        _player.EnableHardwareDecoding = _preferHardwareDecoding;
        if (_player.EnableHardwareDecoding)
            _player.SetAdjustInt(VideoAdjustOption.Enable, 0);
        UpdateDecodingControls();
        ApplyBookmarkStartTime(_media);
        PrepareStartupSubtitles(entry);

        // Lay out the embedded HWND at its playback size before starting the decoder.
        _player.Playing += request.OnPlaying;
        _player.EncounteredError += request.OnError;
        UpdatePlayButton();
        UpdateNavigation();
        Video.UpdateLayout();
        if (_player.Hwnd == IntPtr.Zero)
            Dispatcher.InvokeAsync(StartDecoder, DispatcherPriority.Loaded);
        else
            StartDecoder();

        void StartDecoder()
        {
            if (!_queue.CanStart(request))
                return;
            request.Started = true;
            if (!_player.Play(_media))
            {
                PlaybackFailed("LibVLC no pudo abrir este archivo.");
                return;
            }
            _videoStartupDeadline = Environment.TickCount64 + 2_000;
            OpeningProgress.Visibility = Visibility.Visible;
            _clock.Interval = OpeningInterval;
            _clock.Start();
        }
    }

    private void OnPlayPause(object sender, RoutedEventArgs e) => PlayPause();

    private void PlayPause()
    {
        if (_requestedPlayback && _player?.State == VLCState.Playing)
            _player.SetPause(true);
        else if (_requestedPlayback && _player?.State == VLCState.Paused)
            _player.SetPause(false);
        else if (!_requestedPlayback)
        {
            var entry = QueueList.SelectedItem as QueueEntry ?? _current ?? _queue.Items.FirstOrDefault();
            if (entry is null)
                OpenFiles(play: true);
            else
                PlayItem(entry);
        }
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _manualPlaybackVersion++;
        if (_pendingStart is not null)
        {
            CancelPendingStart();
            return;
        }
        StopPlayback("Reproducción detenida");
    }

    private void StopPlayback(string message, bool announce = true)
    {
        FlushSubtitleAppearance();
        SavePlaybackBookmark();
        CancelPlaybackRequest();
        ClearSrtSelection();
        ResetLiveWindow();
        _previousSubtitleTrack = null;
        ReleaseMedia();
        ResetSubtitleTracks();
        OpeningProgress.Visibility = Visibility.Collapsed;
        UpdateDecodingControls();
        RefreshSubtitleSettings();
        SetVideoVisible(false);
        SetPlaceholder(message, _current?.Title ?? "", allowAction: _current is not null);
        SetStatus(message == "Reproducción detenida" ? "Detenido" : message, activity: announce ? "Playback" : null);
        SyncSeek(0, 0, false);
        UpdatePlayButton();
        UpdateNavigation();
    }

    private void PlaybackFailed(string message)
    {
        if (_queue.Request is { } request)
            request.Failed = true;
        StopPlayback("No se pudo reproducir", announce: false);
        SetStatus(message, error: true);
        HeroDetail.Text = message;
    }

    private void RefreshPlayback()
    {
        if (_player is null || _queue.Request is not { Started: true } request)
            return;

        var state = _player.State;
        if (request.Failed || state == VLCState.Error)
        {
            PlaybackFailed("No se pudo leer el archivo. Revisa su formato y ubicación.");
            return;
        }
        if (state == VLCState.Ended)
        {
            if (!CompletedPlayback(request))
            {
                PlaybackFailed("No se pudo leer el archivo. Revisa su formato y ubicación.");
                return;
            }
            if (_queue.AfterEnd() is { } next)
                PlayItem(next, manual: false);
            else
                StopPlayback("Fin de la reproducción");
            return;
        }
        if (state is not (VLCState.Playing or VLCState.Paused))
            return;

        if (!_streamSettingsApplied)
        {
            _streamSettingsApplied = true;
            ApplyVolume();
            if (_player.Rate != _rate)
                ApplyRate(_rate);
        }

        var hasVideo = _player.VoutCount > 0;
        if (_openingVideo)
        {
            if (!hasVideo && Environment.TickCount64 < _videoStartupDeadline
                && (_player.VideoTrackCount > 0 || _player.AudioTrackCount <= 0))
                return;
            OpeningProgress.Visibility = Visibility.Collapsed;
            _clock.Interval = PlayingInterval;
        }
        if (hasVideo && !_videoVisible)
        {
            SetVideoVisible(true);
            ApplyVideoSettings();
        }
        else if (!hasVideo && (_videoVisible || _lastState != state))
        {
            SetVideoVisible(false);
            SetPlaceholder(_player.VideoTrackCount > 0 ? "Audio sin imagen" : "Reproducción de audio",
                _current?.Title ?? "", allowAction: false);
        }

        RefreshSubtitleSync();
        RefreshPlaybackBookmark(state);
        UpdateSrtSelection();
        if (state != _lastState)
        {
            _lastState = state;
            var label = state == VLCState.Paused ? "En pausa" : "Reproduciendo";
            if (_current is { } entry)
                entry.PlaybackLabel = label;
            SetStatus(state == VLCState.Paused ? label : $"{label} · {_current?.Title}", activity: "Playback");
            UpdatePlayButton();
        }

        var duration = Math.Max(0, _player.Length);
        SyncSeek(Math.Max(0, _player.Time), duration, duration > 0 && _player.IsSeekable);
        if (_panelVisible && SubtitleTab.IsChecked == true)
            RefreshSubtitleSettings();
    }

    // VLC can briefly report Playing even when the demuxer found no playable stream.
    private bool CompletedPlayback(PlaybackRequest request) =>
        request.Played && !request.Failed && (_player?.Length > 0 || _media?.Tracks.Any(
            track => track.TrackType is TrackType.Audio or TrackType.Video) == true);

    private void SetVideoVisible(bool visible, bool opening = false)
    {
        _videoVisible = visible;
        _openingVideo = opening;
        if (!visible)
        {
            _captionClock.Stop();
            UpdateAspectLabel();
        }
        else if (_liveCaptions || _displayedSrt is not null)
            _captionClock.Start();
        Video.Visibility = visible || opening ? Visibility.Visible : Visibility.Collapsed;
        Placeholder.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        UpdateTransportHost();
        UpdateViewportLayout();
    }

    private void SetPlaceholder(string heading, string detail, bool allowAction)
    {
        HeroTitle.Text = heading;
        HeroDetail.Text = detail;
        HeroButton.Content = _current is null ? "Abrir archivos" : "Reproducir";
        HeroButton.Visibility = allowAction ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string text, bool error = false, string? activity = null)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
        StatusText.Foreground = (Brush)FindResource(error ? "ErrorBrush" : "MutedBrush");
        if ((error || activity is not null) && AutomationPeer.ListenerExists(AutomationEvents.Notification))
        {
            var peer = UIElementAutomationPeer.CreatePeerForElement(this);
            peer?.RaiseNotificationEvent(error ? AutomationNotificationKind.ActionAborted : AutomationNotificationKind.ActionCompleted,
                error ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.MostRecent,
                text, error ? "Error" : activity!);
        }
    }

    private void UpdatePlayButton()
    {
        var playing = _requestedPlayback && _player?.State == VLCState.Playing;
        PlayIcon.Text = playing ? "\uE769" : "\uE768";
        var action = playing ? "Pausar" : "Reproducir";
        PlayButton.ToolTip = action + " (Espacio)";
        AutomationProperties.SetName(PlayButton, action);
        StopButton.IsEnabled = _requestedPlayback;
    }

    private void OnNext(object sender, RoutedEventArgs e) => PlayRelative(1);

    private void OnPrevious(object sender, RoutedEventArgs e)
    {
        if (_requestedPlayback && _player is { IsSeekable: true, Time: > 3_000 })
            SeekTo(0);
        else
            PlayRelative(-1);
    }

    private bool PlayRelative(int offset)
    {
        if (_queue.Relative(offset) is not { } next)
            return false;
        PlayItem(next);
        return true;
    }

    private void SyncSeek(long time, long duration, bool canSeek)
    {
        if (!_draggingSeek)
        {
            _syncSeekBar = true;
            SeekBar.Value = duration > 0 ? Math.Clamp((double)time / duration, 0, 1) : 0;
            _syncSeekBar = false;
            UpdateElapsedTime(time);
        }

        SeekBar.IsEnabled = canSeek;
        var second = duration > 0 ? duration / 1000 : -1;
        if (second != _durationSecond)
        {
            _durationSecond = second;
            DurationText.Text = second >= 0 ? FormatTime(duration) : "--:--";
        }
    }

    private void UpdateElapsedTime(long time)
    {
        var second = time / 1000;
        if (_elapsedSecond == second)
            return;
        _elapsedSecond = second;
        ElapsedText.Text = FormatTime(time);
    }

    private void OnSeekDragStarted(object sender, DragStartedEventArgs e) => _draggingSeek = true;

    private void OnSeekDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _draggingSeek = false;
        if (!e.Canceled)
            SeekToFraction(SeekBar.Value);
    }

    private void OnSeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncSeekBar || _player is not { IsSeekable: true, Length: > 0 })
            return;

        if (_draggingSeek)
            UpdateElapsedTime((long)(_player.Length * e.NewValue));
        else
            SeekToFraction(e.NewValue);
    }

    private void SeekToFraction(double fraction)
    {
        if (_player is { IsSeekable: true, Length: > 0 })
            SeekTo((long)(_player.Length * fraction));
    }

    private void Skip(long milliseconds)
    {
        if (_player is { IsSeekable: true, Length: > 0 })
            SeekTo(Math.Clamp(_player.Time + milliseconds, 0, _player.Length));
    }

    private void SeekTo(long position)
    {
        if (_player is not { IsSeekable: true })
            return;
        if (_liveCaptions)
            ResetLiveWindow();
        _resume.Seek(position, Environment.TickCount64);
        _player.Time = position;
    }

    private static string FormatTime(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }
}
