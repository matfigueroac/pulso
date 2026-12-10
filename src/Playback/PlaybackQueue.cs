using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace LumenPlayer;

internal enum RepeatMode { Off, All, Current }

internal sealed class PlaybackQueue<T> where T : class
{
    private readonly QueueItems _items = [];
    public ReadOnlyObservableCollection<T> Items { get; }
    public int CurrentIndex { get; private set; } = -1;
    public PlaybackQueue() => Items = new(_items);
    public void Append(IReadOnlyList<T> entries) => _items.Append(entries);

    private sealed class QueueItems : ObservableCollection<T>
    {
        public void Append(IReadOnlyList<T> entries)
        {
            if (entries.Count == 0)
                return;
            if (entries.Count == 1)
            {
                Add(entries[0]);
                return;
            }

            // WPF collection views cannot consume multi-item Add notifications.
            CheckReentrancy();
            foreach (var entry in entries)
                Items.Add(entry);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
    public T? Current { get; private set; }
    public RepeatMode Repeat { get; private set; }
    public PlaybackRequest? Request { get; private set; }

    public PlaybackRequest Begin(T entry)
    {
        // Sequential playback should never scan the prefix of an increasingly long queue.
        int next = CurrentIndex + 1;
        int index = next < Items.Count && ReferenceEquals(Items[next], entry) ? next
            : ReferenceEquals(Current, entry) ? CurrentIndex : Items.IndexOf(entry);
        if (index < 0)
            throw new ArgumentException("El archivo no está en la cola.", nameof(entry));
        CurrentIndex = index;
        Current = entry;
        return Request = new PlaybackRequest();
    }

    public void Stop() => Request = null;

    public bool CanStart(PlaybackRequest request) => ReferenceEquals(Request, request) && !request.Started;

    public void CycleRepeat() => Repeat = Repeat switch
    {
        RepeatMode.Off => RepeatMode.All,
        RepeatMode.All => RepeatMode.Current,
        _ => RepeatMode.Off
    };

    public T? Relative(int offset)
    {
        if (Items.Count == 0)
            return null;
        int index = Current is null ? 0 : CurrentIndex + offset;
        if (Repeat == RepeatMode.All)
            index = (index + Items.Count) % Items.Count;
        return index >= 0 && index < Items.Count ? Items[index] : null;
    }

    public T? AfterEnd() => Repeat == RepeatMode.Current ? Current : Relative(1);

    public bool Move(int from, int to)
    {
        if (from < 0 || from >= Items.Count || to < 0 || to >= Items.Count || from == to)
            return false;
        if (from == CurrentIndex)
            CurrentIndex = to;
        else if (from < CurrentIndex && to >= CurrentIndex)
            CurrentIndex--;
        else if (from > CurrentIndex && to <= CurrentIndex)
            CurrentIndex++;
        _items.Move(from, to);
        return true;
    }

    public bool PlayNext(T entry)
    {
        if (Current is null || ReferenceEquals(entry, Current))
            return false;
        int from = Items.IndexOf(entry);
        return Move(from, from < CurrentIndex ? CurrentIndex : CurrentIndex + 1);
    }

    public (bool RemovedCurrent, T? Replacement, int Selection) Remove(T entry)
    {
        int index = Items.IndexOf(entry);
        if (index < 0)
            return (false, null, -1);
        if (index == CurrentIndex)
            CurrentIndex = -1;
        else if (index < CurrentIndex)
            CurrentIndex--;
        _items.RemoveAt(index);
        int selection = Math.Min(index, Items.Count - 1);
        if (!ReferenceEquals(Current, entry))
            return (false, null, selection);

        var replacement = Request is not null && selection >= 0 ? Items[selection] : null;
        Stop();
        Current = null;
        return (true, replacement, selection);
    }
}

internal sealed class PlaybackRequest
{
    public bool Started { get; set; }
    public volatile bool Played;
    public volatile bool Failed;
    public void OnPlaying(object? sender, EventArgs e) => Played = true;
    public void OnError(object? sender, EventArgs e) => Failed = true;
}
