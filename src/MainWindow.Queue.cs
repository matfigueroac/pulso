using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LumenPlayer;

public partial class MainWindow
{
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private bool Filtering => QueueList.Items.Filter is not null;

    private void FocusQueueSearch()
    {
        ShowSidePanel(QueueTab);
        QueueSearch.Focus();
        QueueSearch.SelectAll();
    }

    private void OnQueueSearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchDelay.Stop();
        if (string.IsNullOrWhiteSpace(QueueSearch.Text))
            ApplyQueueSearch();
        else
            _searchDelay.Start();
    }

    private void ApplyQueueSearch()
    {
        _searchDelay.Stop();
        var query = QueueSearch.Text.Trim();
        var selected = QueueList.SelectedItem ?? _current;
        QueueList.Items.Filter = query.Length == 0 ? null :
            item => ((QueueEntry)item).Title.Contains(query, StringComparison.OrdinalIgnoreCase);
        if (selected is not null && QueueList.Items.Contains(selected))
            QueueList.SelectedItem = selected;
        else if (QueueList.Items.Count > 0)
            QueueList.SelectedIndex = 0;
        if (QueueList.SelectedItem is { } match)
            QueueList.ScrollIntoView(match);
        UpdateQueue();
    }

    private void OnClearQueueSearch(object sender, RoutedEventArgs e)
    {
        QueueSearch.Clear();
        QueueSearch.Focus();
    }

    private void OnQueueSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Down))
            return;
        e.Handled = true;
        if (_searchDelay.IsEnabled)
            ApplyQueueSearch();
        if (QueueList.SelectedItem is not QueueEntry entry)
            return;
        if (e.Key == Key.Enter)
            PlayItem(entry);
        QueueList.Focus();
    }

    private void OnPlayNext(object sender, RoutedEventArgs e)
    {
        if (QueueList.SelectedItem is not QueueEntry entry || !_queue.PlayNext(entry))
            return;
        QueueSearch.Clear();
        QueueList.SelectedItem = entry;
        QueueList.ScrollIntoView(entry);
        UpdateQueue();
        SetStatus($"Siguiente · {entry.Title}", activity: "Queue");
    }

    private void OnLocateCurrent(object sender, RoutedEventArgs e)
    {
        if (_current is null)
            return;
        QueueSearch.Clear();
        QueueList.SelectedItem = _current;
        QueueList.ScrollIntoView(_current);
        QueueList.Focus();
    }

    private void OnQueueDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(QueueList, (DependencyObject)e.OriginalSource) is ListBoxItem { Content: QueueEntry entry })
            PlayItem(entry);
    }

    private void OnQueueKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Up or Key.Down)
            MoveSelected(e.Key == Key.Up ? -1 : 1);
        else if (e.Key == Key.Enter && QueueList.SelectedItem is QueueEntry entry)
            PlayItem(entry);
        else if (e.Key == Key.Delete)
            RemoveSelected();
        else
            return;
        e.Handled = true;
    }

    private void OnQueueSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RemoveButton is not null)
            UpdateQueueActions();
    }

    private void UpdateQueueActions()
    {
        var index = QueueList.SelectedIndex;
        RemoveButton.IsEnabled = index >= 0;
        MoveUpButton.IsEnabled = !Filtering && index > 0;
        MoveDownButton.IsEnabled = !Filtering && index >= 0 && index < _queue.Items.Count - 1;
        PlayNextButton.IsEnabled = _current is not null && _queue.Repeat != RepeatMode.Current
            && QueueList.SelectedItem is QueueEntry entry && entry != _current && entry != _queue.Relative(1);
        LocateCurrentButton.IsEnabled = _current is not null;
    }

    private void OnMoveUp(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void OnMoveDown(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void MoveSelected(int offset)
    {
        if (Filtering)
            return;
        int from = QueueList.SelectedIndex;
        int to = from + offset;
        if (!_queue.Move(from, to))
            return;

        QueueList.SelectedIndex = to;
        QueueList.ScrollIntoView(_queue.Items[to]);
        UpdateQueue();
        SetStatus($"Posición {to + 1} de {_queue.Items.Count} · {_queue.Items[to].Title}", activity: "Queue");
    }

    private void OnRemove(object sender, RoutedEventArgs e) => RemoveSelected();

    private void RemoveSelected()
    {
        if (QueueList.SelectedItem is not QueueEntry entry)
            return;

        if (ReferenceEquals(entry, _pendingStart))
            CancelPendingStart();
        if (ReferenceEquals(entry, _current))
        {
            SavePlaybackBookmark();
            FlushSubtitleAppearance();
            DetachPlaybackEvents();
            entry.PlaybackLabel = null;
        }
        int visibleIndex = QueueList.SelectedIndex;
        var removal = _queue.Remove(entry);
        if (removal.RemovedCurrent)
        {
            if (removal.Replacement is { } next)
                PlayItem(next);
            else
            {
                StopPlayback("Sin reproducción");
                LoadSubtitleAppearance();
                Title = "Pulso";
                NowPlaying.Text = "Sin reproducción";
                NowPlaying.ToolTip = null;
                SetPlaceholder("Arrastra un archivo aquí", "Reproduce video o audio desde tu equipo.", allowAction: true);
                SetStatus("");
            }
        }
        if (QueueList.Items.Count > 0 && QueueList.SelectedIndex < 0)
            QueueList.SelectedIndex = Math.Min(visibleIndex, QueueList.Items.Count - 1);
        UpdateQueue();
    }

    private void OnRepeat(object sender, RoutedEventArgs e)
    {
        _queue.CycleRepeat();
        var label = _queue.Repeat switch
        {
            RepeatMode.All => "Repetir toda la cola",
            RepeatMode.Current => "Repetir archivo actual",
            _ => "Repetición desactivada"
        };
        RepeatButton.Foreground = (Brush)FindResource(_queue.Repeat == RepeatMode.Off ? "MutedBrush" : "AccentBrush");
        RepeatIcon.Text = _queue.Repeat == RepeatMode.Current ? "\uE8ED" : "\uE8EE";
        RepeatButton.ToolTip = label;
        AutomationProperties.SetName(RepeatButton, label);
        UpdateQueue();
    }

    private void UpdateQueue()
    {
        var count = _queue.Items.Count;
        var visible = QueueList.Items.Count;
        QueueCount.Text = Filtering ? $"{visible} de {count}" : count == 1 ? "1 archivo" : $"{count} archivos";
        QueueList.Visibility = visible > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyQueue.Visibility = visible > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyQueueText.Text = Filtering ? "Sin coincidencias. Prueba con otro nombre."
            : "Arrastra archivos o una carpeta aquí para agregarlos a la cola.";
        UpdateQueueActions();
        UpdateNavigation();
    }

    private void UpdateNavigation()
    {
        var count = _queue.Items.Count;
        var index = _queue.CurrentIndex;
        PreviousButton.IsEnabled = index >= 0 && (index > 0 || _requestedPlayback || _queue.Repeat == RepeatMode.All);
        NextButton.IsEnabled = count > 0 && (index < count - 1 || _queue.Repeat == RepeatMode.All);
    }

    private sealed class QueueEntry(ImportedMedia item) : INotifyPropertyChanged
    {
        private string? _playbackLabel;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Location { get; } = item.Path;
        public string DisplayLocation => Location;
        public string Title { get; } = Path.GetFileName(item.Path);
        public string Format => Path.GetExtension(Location).ToUpperInvariant().TrimStart('.');
        public string Icon => "\uE714";
        public List<string> Subtitles { get; } = item.Subtitles;
        public SubtitleSyncStore SubtitleSync => field ??= new(Location);
        public bool HasExplicitSubtitles { get; set; } = item.ExplicitSubtitles;

        public string AccessibleName => PlaybackLabel is { } label ? $"{label}. {Title}" : Title;

        public string? PlaybackLabel
        {
            get => _playbackLabel;
            set
            {
                if (_playbackLabel == value)
                    return;
                _playbackLabel = value;
                PropertyChanged?.Invoke(this, new(nameof(PlaybackLabel)));
                PropertyChanged?.Invoke(this, new(nameof(AccessibleName)));
            }
        }

        public bool TakeExplicitSubtitles()
        {
            var explicitSubtitles = HasExplicitSubtitles;
            HasExplicitSubtitles = false;
            return explicitSubtitles;
        }
    }
}
