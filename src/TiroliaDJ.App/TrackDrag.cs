using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

/// <summary>Starts a drag of one or more Tracks from a list/grid; decks and the queue accept the drop.</summary>
public static class TrackDrag
{
    /// <summary>Marker format on the drag payload; the actual tracks travel in-process via <see cref="CurrentTracks"/>.</summary>
    public static readonly DataFormat<string> Format = DataFormat.CreateStringApplicationFormat("tiroliadj-track");

    public static IReadOnlyList<Track>? CurrentTracks { get; private set; }

    /// <summary>
    /// A drag of songs begins (the main window brings the jingle board forward: the library, which just came to the
    /// front because it was clicked, would otherwise cover the board it overlaps).
    /// </summary>
    public static event Action? Started;
    public static Track? Current => CurrentTracks is { Count: > 0 } t ? t[0] : null;
    public static bool CurrentFromQueue { get; private set; }
    /// <summary>For drags that start in the queue: the item's position there (used to reorder).</summary>
    public static int CurrentQueueIndex { get; private set; } = -1;

    /// <param name="getSelected">The current selection of the source control.</param>
    /// <param name="indexAt">
    /// Optional, for the queue: the position of the row the press landed on, worked out from what was pressed. Never
    /// from the selection: at press time the list has not selected the pressed row yet, so the selection is still the
    /// PREVIOUS row.
    /// </param>
    public static void Attach(Control source, Func<IReadOnlyList<Track>> getSelected, bool fromQueue, Func<Visual?, int>? indexAt = null)
    {
        Point start = default;
        bool pressed = false;
        PointerPressedEventArgs? pressedArgs = null;
        IReadOnlyList<Track> snapshot = Array.Empty<Track>();
        Track? pressedTrack = null;
        int pressedIndex = -1;

        source.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(source);
            pressed = true; pressedArgs = e;
            // Tunnel phase: the control has not changed the selection yet, so a multi-selection can still be dragged as a whole.
            snapshot = getSelected();
            pressedIndex = indexAt?.Invoke(e.Source as Visual) ?? -1;
            pressedTrack = null;
            for (var v = e.Source as Visual; v != null; v = v.GetVisualParent())
            {
                if (v is StyledElement { DataContext: Track t }) { pressedTrack = t; break; }
                if (v is StyledElement { DataContext: HistoryEntry h }) { pressedTrack = h.Track; break; }   // history rows drag their track
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        source.AddHandler(InputElement.PointerReleasedEvent, (_, _) => pressed = false,
            Avalonia.Interactivity.RoutingStrategies.Tunnel);

        source.AddHandler(InputElement.PointerMovedEvent, async (_, e) =>
        {
            if (!pressed || pressedArgs == null || !e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
            var d = e.GetPosition(source) - start;
            if (Math.Abs(d.X) + Math.Abs(d.Y) < 8) return;
            pressed = false;
            if (pressedTrack == null) return;                       // pressed on a header or scrollbar, not on a track
            CurrentTracks = snapshot.Contains(pressedTrack) ? snapshot : new[] { pressedTrack };
            CurrentFromQueue = fromQueue;
            CurrentQueueIndex = fromQueue ? pressedIndex : -1;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(Format, "track"));
            try { Started?.Invoke(); } catch (Exception ex) { Log.Warn("Starting a drag: " + ex.Message); }
            try { await DragDrop.DoDragDropAsync(pressedArgs, data, DragDropEffects.Copy | DragDropEffects.Move); }
            finally { CurrentTracks = null; CurrentQueueIndex = -1; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }
}
