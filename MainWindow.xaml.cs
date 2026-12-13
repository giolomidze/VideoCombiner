using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using Path = System.IO.Path;

namespace VideoCombinerGUI
{
    /// <summary>
    /// A small sequence editor: the clip list is the sequence, shown end to end on one timeline. VLC plays it piece
    /// by piece; when paused, the exact frame under the playhead is decoded by FFmpeg and shown instead (VLC's paused
    /// seeks show the nearest keyframe, and its reported time lags the picture). Edits act on the piece under the
    /// playhead.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly string _ffmpegPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "external", "ffmpeg.exe");
        private readonly VideoCombiner _videoCombiner;
        private readonly FrameGrabber _frameGrabber;
        private static readonly string[] ValidVideoExtensions = { ".mp4", ".avi", ".mkv", ".webm", ".mov" };
        private readonly ObservableCollection<ClipEntry> _videoFiles = new();

        // Sources (probed once per file) and the sequence built from them
        private readonly Dictionary<string, SourceInfo> _sources = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _probeErrors = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _probing = new(StringComparer.OrdinalIgnoreCase);
        private Sequence? _sequence;

        // Playhead and playback
        private TimeSpan _playhead;
        private LibVLC? _libVlc;
        private MediaPlayer? _player;
        private Media? _media;
        private bool _isPlaying;
        private int _playingIndex;
        private int _playGeneration;
        private bool _resumeAfterScrub;

        // VLC reports its time only every ~0.3 s, so between reports the playhead runs on a stopwatch.
        private TimeSpan _clockBase;
        private readonly System.Diagnostics.Stopwatch _clock = new();
        private readonly System.Windows.Threading.DispatcherTimer _clockTimer =
            new(System.Windows.Threading.DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };

        // Frames shown while paused: the proxy's at once, then the sharp one when the playhead rests
        private readonly Dictionary<string, ScrubProxy> _proxies = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _proxyQueue = new(1);
        private readonly System.Windows.Threading.DispatcherTimer _settleTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
        private bool _grabRunning;
        private bool _grabPending;
        private (string File, TimeSpan Time, bool Sharp)? _shown;

        // UI state
        private bool _isCombining;
        private CancellationTokenSource? _combineCts;
        private bool _isScrubbing;
        private bool _updatingSeekSlider;
        private bool _updatingRadios;
        private bool _syncingSelection;
        private bool _restoring;
        private readonly Stack<(List<(string Path, TimeSpan? Start, TimeSpan? End, CutMode Mode)> Entries, TimeSpan Playhead)> _undo = new();

        // Timeline visuals
        private readonly List<Border> _pieceViews = new();
        private readonly Rectangle _playheadLine = new() { Width = 2, Fill = Brushes.Red, IsHitTestVisible = false };

        private static readonly Brush[] FileBrushes =
        {
            new SolidColorBrush(Color.FromRgb(0xC9, 0xDC, 0xF2)),
            new SolidColorBrush(Color.FromRgb(0xD3, 0xEA, 0xC8)),
            new SolidColorBrush(Color.FromRgb(0xF6, 0xDD, 0xB8)),
            new SolidColorBrush(Color.FromRgb(0xE4, 0xD2, 0xF0)),
            new SolidColorBrush(Color.FromRgb(0xF4, 0xCC, 0xCC)),
        };
        private static readonly Brush MismatchBrush = new SolidColorBrush(Color.FromRgb(0xF0, 0x80, 0x80));
        private static readonly Brush PieceBorderBrush = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
        private static readonly Brush CurrentPieceBorderBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x78, 0xD2));

        public MainWindow()
        {
            InitializeComponent();

            _videoCombiner = new VideoCombiner(_ffmpegPath);
            _videoCombiner.ProcessingProgressChanged += OnProcessingProgressChanged;
            _frameGrabber = new FrameGrabber(_ffmpegPath);

            VideoListBox.ItemsSource = _videoFiles;
            _videoFiles.CollectionChanged += VideoFiles_CollectionChanged;

            VideoListBox.AllowDrop = true;
            VideoListBox.Drop += VideoListBox_Drop;
            VideoListBox.SelectionChanged += VideoListBox_SelectionChanged;
            CombineButton.Click += CombineButton_Click;

            _clockTimer.Tick += (_, _) => AdvancePlayhead();
            _settleTimer.Tick += (_, _) =>
            {
                _settleTimer.Stop();
                GrabSharpFrame();
            };
            Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;

            // Files passed on the command line ("Open with", or scripts) are added like dropped files.
            AddFiles(Environment.GetCommandLineArgs().Skip(1).Where(File.Exists));
            UpdateActionButtons();
        }

        #region List

        private void AddFiles(IEnumerable<string> files)
        {
            var added = files.Where(IsValidVideoFile)
                // Splits deliberately share a file, but adding a file that's already listed is ignored.
                .Where(file => !_videoFiles.Any(e => string.Equals(e.FilePath, file, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (added.Count == 0) return;

            if (_videoFiles.Count > 0) PushUndo();
            foreach (var file in added) _videoFiles.Add(new ClipEntry(file));
            UpdateButtonStates();
        }

        private async void CombineButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isCombining)
            {
                _combineCts?.Cancel();
                return;
            }

            if (VideoListBox.Items.Count == 0)
            {
                MessageBox.Show("No videos selected for combining.", "Warning", MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            Pause();
            if (_incompatibility != null)
            {
                MessageBox.Show(_incompatibility + "\n\nRemove the clip, or convert it to match the others first.",
                    "Clips don't match", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var defaultExtension = OutputFormat.GetDefaultExtension(_videoFiles.Select(f => f.FilePath));
            var saveFileDialog = new SaveFileDialog
            {
                Filter = OutputFormat.BuildSaveDialogFilter(),
                FilterIndex = OutputFormat.GetFilterIndex(defaultExtension),
                DefaultExt = defaultExtension,
                AddExtension = true,
                Title = "Save Combined Video As",
                FileName = "combined_video" + defaultExtension
            };

            if (saveFileDialog.ShowDialog() == true)
            {
                await CombineVideosAsync(saveFileDialog.FileName);
            }
        }

        private async Task CombineVideosAsync(string outputFileName)
        {
            try
            {
                _isCombining = true;
                _combineCts = new CancellationTokenSource();
                UpdateActionButtons();

                var method = FastExportRadio.IsChecked == true ? PreciseMethod.Fast : PreciseMethod.Full;
                await _videoCombiner.CombineAsync(_videoFiles.ToList(), outputFileName, _combineCts.Token, method);

                MessageBox.Show("Videos combined successfully!", "Success", MessageBoxButton.OK,
                    MessageBoxImage.Information);
                _undo.Clear();
                _videoFiles.Clear();
            }
            catch (OperationCanceledException)
            {
                PreviewStatusText.Text = "Combine cancelled. No file was changed.";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"An error occurred: {ex.Message}", "Error", MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                _isCombining = false;
                _combineCts?.Dispose();
                _combineCts = null;
                UpdateActionButtons();
                ResetProgressBar();
            }
        }

        private void VideoFiles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null)
                foreach (ClipEntry old in e.OldItems) old.PropertyChanged -= Entry_PropertyChanged;
            if (e.NewItems != null)
                foreach (ClipEntry added in e.NewItems) added.PropertyChanged += Entry_PropertyChanged;

            UpdateButtonStates();
            if (_restoring) return;
            ProbeNewSources();
            RebuildSequence();
        }

        private void Entry_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!_restoring &&
                e.PropertyName is nameof(ClipEntry.Start) or nameof(ClipEntry.End) or nameof(ClipEntry.Mode))
                RebuildSequence();
        }

        private void VideoListBox_Drop(object sender, DragEventArgs e)
        {
            // Handle file drops (external files)
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
                AddFiles(files);
                e.Handled = true;
            }
        }

        private void VideoListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Don't start drag if clicking on a button
            if (FindAncestor<Button>((DependencyObject)e.OriginalSource) != null)
                return;

            if (sender is ListBox listBox)
            {
                var item = FindAncestor<ListBoxItem>((DependencyObject)e.OriginalSource);
                if (item?.Content is ClipEntry entry)
                {
                    listBox.SelectedItem = entry;

                    // Start drag operation
                    var dragData = new DataObject(typeof(ClipEntry), entry);
                    DragDrop.DoDragDrop(listBox, dragData, DragDropEffects.Move);
                }
            }
        }

        private void VideoListBox_DragOver(object sender, DragEventArgs e)
        {
            // Allow drop if it's a file drop or if we're dragging an entry internally
            if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(typeof(ClipEntry)))
            {
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            }
        }

        private void VideoListBox_DropReorder(object sender, DragEventArgs e)
        {
            // Handle file drops first (external files)
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                VideoListBox_Drop(sender, e);
                return;
            }

            // Handle internal reordering
            if (e.Data.GetData(typeof(ClipEntry)) is ClipEntry dragged)
            {
                var targetItem = FindAncestor<ListBoxItem>((DependencyObject)e.OriginalSource);
                if (targetItem?.Content is not ClipEntry target || target == dragged)
                {
                    // Dropped on empty space or on itself
                    return;
                }

                var draggedIndex = _videoFiles.IndexOf(dragged);
                var targetIndex = _videoFiles.IndexOf(target);

                if (draggedIndex >= 0 && targetIndex >= 0 && draggedIndex != targetIndex)
                {
                    PushUndo();
                    _videoFiles.Move(draggedIndex, targetIndex);
                    SeekToEntry(dragged);
                }

                e.Handled = true;
            }
        }

        private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T ancestor)
                    return ancestor;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private void MoveUpButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ClipEntry entry })
            {
                var index = _videoFiles.IndexOf(entry);
                if (index > 0)
                {
                    PushUndo();
                    _videoFiles.Move(index, index - 1);
                    SeekToEntry(entry);
                }
            }
        }

        private void MoveDownButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ClipEntry entry })
            {
                var index = _videoFiles.IndexOf(entry);
                if (index >= 0 && index < _videoFiles.Count - 1)
                {
                    PushUndo();
                    _videoFiles.Move(index, index + 1);
                    SeekToEntry(entry);
                }
            }
        }

        private void RemoveButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ClipEntry entry })
            {
                Pause();
                PushUndo();
                _videoFiles.Remove(entry);
            }
        }

        private void VideoListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateButtonStates();
            // Clicking a list entry moves the playhead to that piece (unless the selection is just following it).
            if (!_syncingSelection && VideoListBox.SelectedItem is ClipEntry entry) SeekToEntry(entry);
        }

        private void UpdateButtonStates()
        {
            // Update button states for all items
            Dispatcher.BeginInvoke(new Action(() =>
            {
                for (int i = 0; i < VideoListBox.Items.Count; i++)
                {
                    if (VideoListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container &&
                        FindDescendant<Grid>(container) is { Children.Count: >= 3 } grid)
                    {
                        if (grid.Children[0] is Button upButton) upButton.IsEnabled = i > 0;
                        if (grid.Children[1] is Button downButton) downButton.IsEnabled = i < VideoListBox.Items.Count - 1;
                    }
                }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                if (FindDescendant<T>(child) is { } nested) return nested;
            }
            return null;
        }

        private static bool IsValidVideoFile(string file)
        {
            return ValidVideoExtensions.Contains(Path.GetExtension(file).ToLower());
        }

        private void OnProcessingProgressChanged(double progress)
        {
            Dispatcher.Invoke(() =>
            {
                LoadingProgressBar.Value = progress;
                ProcessingText.Text = $"Processing: {progress:F2}%";
            });
        }

        private void ResetProgressBar()
        {
            LoadingProgressBar.Value = 0;
            ProcessingText.Text = "Processing: 0%";
        }

        #endregion

        #region Sequence

        /// <summary>Reads keyframes and timing of files not seen yet (once per file; shared by its pieces).</summary>
        private void ProbeNewSources()
        {
            foreach (var path in _videoFiles.Select(e => e.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                if (_sources.ContainsKey(path) || _probing.Contains(path) || _probeErrors.ContainsKey(path)) continue;
                _ = ProbeAsync(path);
            }
        }

        private async Task ProbeAsync(string path)
        {
            _probing.Add(path);
            try
            {
                _sources[path] = await _videoCombiner.Probe.GetSourceInfoAsync(path);
                _ = BuildProxyAsync(_sources[path]);
            }
            catch (Exception ex)
            {
                _probeErrors[path] = ex.Message;
            }
            finally
            {
                _probing.Remove(path);
            }
            RebuildSequence();
        }

        /// <summary>Lays the list out as a sequence and redraws the timeline. Keeps the playhead where it was.</summary>
        private void RebuildSequence()
        {
            if (_isPlaying) Pause();

            var broken = _videoFiles.FirstOrDefault(e => _probeErrors.ContainsKey(e.FilePath));
            var waiting = _videoFiles.Count(e => !_sources.ContainsKey(e.FilePath));
            if (_videoFiles.Count == 0 || broken != null || waiting > 0)
            {
                _sequence = null;
                RenderTimeline();
                StillImage.Visibility = Visibility.Collapsed;
                _shown = null;
                EmptyText.Visibility = Visibility.Visible;
                EmptyText.Text = _videoFiles.Count == 0
                    ? "Drop video files on the list to start."
                    : broken != null
                        ? $"Can't read {broken.Name}: {_probeErrors[broken.FilePath]}"
                        : $"Reading {waiting} clip{(waiting == 1 ? "" : "s")}…";
                PreviewStatusText.Text = "";
                CurrentClipText.Text = "";
                TimeText.Text = "00:00.000 / 00:00";
                UpdateActionButtons();
                return;
            }

            _sequence = Sequence.Build(_videoFiles.Select(e => (e, _sources[e.FilePath])));
            EmptyText.Visibility = Visibility.Collapsed;
            _lengthUpdating = true;
            SeekSlider.Maximum = Math.Max(1, _sequence.Length.TotalMilliseconds);
            _lengthUpdating = false;
            // Ticks mark keyframes: Slider.Ticks are drawn when TickPlacement isn't None (WPF docs).
            SeekSlider.Ticks = new DoubleCollection(_sequence.KeyframeTimes().Select(t => t.TotalMilliseconds));

            _playhead = _sequence.SnapToFrame(Clamp(_playhead, TimeSpan.Zero, _sequence.Length));
            _incompatibility = SourceInfo.Incompatibility(_sequence.Pieces.Select(p => p.Source).ToList());
            RenderTimeline();
            UpdatePlayheadUi();
            ShowStill();
            UpdateActionButtons();
            if (_incompatibility != null) PreviewStatusText.Text = "⚠ Can't combine: " + _incompatibility;
        }

        /// <summary>Why the current clips can't be joined losslessly, or null.</summary>
        private string? _incompatibility;

        private bool _lengthUpdating;

        private void RenderTimeline()
        {
            ClipStrip.Children.Clear();
            _pieceViews.Clear();
            if (_sequence == null) return;

            var files = _sequence.Pieces.Select(p => p.Source.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var reference = _sequence.Pieces[0].Source.FormatSummary;
            foreach (var piece in _sequence.Pieces)
            {
                var mismatch = piece.Source.FormatSummary != reference;
                var color = FileBrushes[files.FindIndex(f => string.Equals(f, piece.Source.FilePath,
                    StringComparison.OrdinalIgnoreCase)) % FileBrushes.Length];
                var range = $"{TimelineLayout.FormatPreciseTime(piece.From)} – {TimelineLayout.FormatPreciseTime(piece.To)}";
                var view = new Border
                {
                    Background = mismatch ? MismatchBrush : color,
                    BorderBrush = PieceBorderBrush,
                    BorderThickness = new Thickness(1),
                    Height = ClipStrip.Height,
                    ToolTip = $"{piece.Entry.Name}\nSource {range} ({TimelineLayout.FormatPreciseTime(piece.Length)})\n" +
                              piece.Source.FormatSummary +
                              (piece.Entry.Mode == CutMode.Precise ? "\nPrecise cuts" : "") +
                              (mismatch ? "\n⚠ Doesn't match the first clip, so it can't be joined losslessly." : ""),
                    Child = new StackPanel
                    {
                        Margin = new Thickness(4, 2, 4, 2),
                        Children =
                        {
                            new TextBlock { Text = piece.Entry.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = range, FontSize = 11, Foreground = Brushes.DimGray, TextTrimming = TextTrimming.CharacterEllipsis },
                        },
                    },
                };
                ClipStrip.Children.Add(view);
                _pieceViews.Add(view);
            }

            _playheadLine.Height = ClipStrip.Height;
            ClipStrip.Children.Add(_playheadLine);
            LayoutTimeline();
        }

        /// <summary>
        /// Places pieces and the playhead on the seek slider's own scale and pixel range, so they line up with it.
        /// </summary>
        private void LayoutTimeline()
        {
            if (_sequence == null) return;

            var (trackLeft, trackWidth) = GetSeekTrackRange();
            for (var i = 0; i < _pieceViews.Count; i++)
            {
                var piece = _sequence.Pieces[i];
                var (left, width) = TimelineLayout.Place(piece.Start, piece.Length, _sequence.Length, trackLeft, trackWidth);
                Canvas.SetLeft(_pieceViews[i], left);
                _pieceViews[i].Width = Math.Max(0, width - 2); // a visible gap marks every cut
            }

            Canvas.SetLeft(_playheadLine, TimelineLayout.X(_playhead, _sequence.Length, trackLeft, trackWidth) - 1);
        }

        /// <summary>
        /// Pixel range, in clip-strip coordinates, that the slider maps its Minimum..Maximum onto. WPF's
        /// <see cref="Track"/> (the Slider template part PART_Track) moves the thumb's centre from half a thumb
        /// in from the left edge to half a thumb in from the right edge.
        /// </summary>
        private (double Left, double Width) GetSeekTrackRange()
        {
            if (SeekSlider.Template?.FindName("PART_Track", SeekSlider) is Track { ActualWidth: > 0 } track)
            {
                var origin = track.TranslatePoint(new Point(0, 0), ClipStrip);
                var thumbWidth = track.Thumb?.ActualWidth ?? 0;
                return (origin.X + thumbWidth / 2, track.ActualWidth - thumbWidth);
            }

            return (0, ClipStrip.ActualWidth);
        }

        private void ClipStrip_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutTimeline();

        /// <summary>
        /// Pressing anywhere on the timeline or the slider moves the playhead there and keeps it under the mouse until
        /// the button is released. (The slider's own dragging only follows the mouse from its thumb.)
        /// </summary>
        private void Scrub_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_sequence == null || sender is not UIElement { IsEnabled: true } element) return;
            _resumeAfterScrub = _isPlaying;
            Pause();
            _isScrubbing = true;
            element.CaptureMouse();
            ScrubTo(e.GetPosition(ClipStrip).X);
            e.Handled = true;
        }

        private void Scrub_MouseMove(object sender, MouseEventArgs e)
        {
            if (_isScrubbing) ScrubTo(e.GetPosition(ClipStrip).X);
        }

        private void Scrub_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_isScrubbing) ((UIElement)sender).ReleaseMouseCapture();
        }

        private void Scrub_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (!_isScrubbing) return;
            _isScrubbing = false;
            if (_resumeAfterScrub) Play();
        }

        private void ScrubTo(double x)
        {
            if (_sequence == null) return;
            var (trackLeft, trackWidth) = GetSeekTrackRange();
            if (trackWidth > 0) Seek(_sequence.Length * Math.Clamp((x - trackLeft) / trackWidth, 0, 1));
        }

        /// <summary>Updates everything that follows the playhead: slider, red line, time, current piece.</summary>
        private void UpdatePlayheadUi()
        {
            if (_sequence == null) return;

            _updatingSeekSlider = true;
            SeekSlider.Value = _playhead.TotalMilliseconds;
            _updatingSeekSlider = false;
            LayoutTimeline();
            TimeText.Text = $"{TimelineLayout.FormatPreciseTime(_playhead)} / {TimelineLayout.FormatTime(_sequence.Length)}";

            var index = _sequence.IndexAt(_playhead);
            for (var i = 0; i < _pieceViews.Count; i++)
            {
                _pieceViews[i].BorderBrush = i == index ? CurrentPieceBorderBrush : PieceBorderBrush;
                _pieceViews[i].BorderThickness = new Thickness(i == index ? 3 : 1);
            }
            if (index < 0) return;

            var piece = _sequence.Pieces[index];
            CurrentClipText.Text = $"Piece {index + 1}/{_sequence.Pieces.Count}: {piece.Entry.Name} " +
                                   $"@ {TimelineLayout.FormatPreciseTime(piece.ToSource(_playhead))}";

            _updatingRadios = true;
            SnapRadio.IsChecked = !CutPlanner.UsesPrecise(piece.Entry, piece.Source);
            PreciseRadio.IsChecked = CutPlanner.UsesPrecise(piece.Entry, piece.Source);
            PreciseRadio.IsEnabled = !_isCombining && piece.Source.PreciseUnavailableReason is null;
            PreciseReasonText.Text = piece.Source.PreciseUnavailableReason ?? "";
            _updatingRadios = false;

            if (VideoListBox.SelectedItem != piece.Entry)
            {
                _syncingSelection = true;
                VideoListBox.SelectedItem = piece.Entry;
                VideoListBox.ScrollIntoView(piece.Entry);
                _syncingSelection = false;
            }
        }

        private void UpdateActionButtons()
        {
            var ready = _sequence is { Pieces.Count: > 0 } && !_isCombining;
            CombineButton.IsEnabled = _isCombining || _videoFiles.Count > 0;
            CombineButton.Content = _isCombining ? "Cancel" : "Combine Videos";
            VideoListBox.IsEnabled = !_isCombining;
            UpdateExportPanel();
            foreach (var control in new Control[]
                     {
                         PlayPauseButton, PrevFrameButton, NextFrameButton, SeekSlider, SplitButton, SetStartButton,
                         SetEndButton, DeletePieceButton, ResetCutButton, PrevKeyframeButton, NextKeyframeButton, SnapRadio,
                     })
                control.IsEnabled = ready;
            if (!ready) PreciseRadio.IsEnabled = false;
            UndoButton.IsEnabled = !_isCombining && _undo.Count > 0;
        }

        /// <summary>Shows how Precise cuts will be exported, with what each choice costs.</summary>
        private void UpdateExportPanel()
        {
            var reencodes = _sequence is { Pieces.Count: > 0 } && _incompatibility == null &&
                            VideoCombiner.NeedsReencoding(_videoFiles, _sources);
            ExportPanel.Visibility = reencodes ? Visibility.Visible : Visibility.Collapsed;
            ExportPanel.IsEnabled = !_isCombining;
            if (!reencodes) return;

            var sources = _sequence!.Pieces.Select(p => p.Source).ToList();
            var fastReason = sources.Select(s => s.FastUnavailableReason).FirstOrDefault(r => r != null);
            FastExportRadio.IsEnabled = fastReason == null;
            if (fastReason != null) FullExportRadio.IsChecked = true;

            var notes = new List<string>();
            if (FastExportRadio.IsChecked == true)
                notes.Add("Copied parts stay untouched, but some players (QuickTime and iPhone among them) may not play the result.");
            else
                notes.Add("Everything is re-encoded at high quality. 4K can take several minutes.");
            if (sources.Any(s => s.HasDolbyVision))
                notes.Add(FastExportRadio.IsChecked == true
                    ? "Re-encoded frames lose Dolby Vision data."
                    : "Dolby Vision isn't kept; the video stays 10-bit HDR.");
            if (fastReason != null) notes.Add(fastReason);
            ExportNoteText.Text = string.Join(" ", notes);
        }

        private void ExportRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) UpdateExportPanel();
        }

        #endregion

        #region Playback

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                // Optional with the VideoLAN.LibVLC.* native packages, but calling it here surfaces a missing or
                // mismatched libvlc as a VLCException at startup instead of on first playback.
                Core.Initialize();
                _libVlc = new LibVLC("--no-video-title-show");
            }
            catch (Exception ex)
            {
                PreviewStatusText.Text = $"Playback unavailable: {ex.Message}";
                return;
            }

            _player = new MediaPlayer(_libVlc) { Volume = (int)VolumeSlider.Value };
            _player.TimeChanged += (_, args) => OnPlayerEvent(() => OnPlayerTimeChanged(args.Time));
            _player.Playing += (_, _) => OnPlayerEvent(OnPlaying);
            _player.EndReached += (_, _) => OnPlayerEvent(OnPieceEnded);
            _player.EncounteredError += (_, _) => OnPlayerEvent(() =>
            {
                Pause();
                PreviewStatusText.Text = "Playback error.";
            });
            PreviewVideoView.MediaPlayer = _player;
            UpdateActionButtons();
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            _combineCts?.Cancel();
            _settleTimer.Stop();
            foreach (var proxy in _proxies.Values) proxy.Dispose();
            _closed = true;
            _isPlaying = false;
            _clockTimer.Stop();
            PreviewVideoView.MediaPlayer = null;
            _player?.Stop();
            _player?.Dispose();
            _player = null;
            _media?.Dispose();
            _libVlc?.Dispose();
            _libVlc = null;
        }

        /// <summary>
        /// LibVLC raises events on its own threads, and calling back into LibVLC from them can freeze the app
        /// (LibVLCSharp best practices), so handling moves to the UI thread with BeginInvoke (never Invoke:
        /// <see cref="MediaPlayer.Stop"/> on the UI thread waits for VLC's threads). Events from a piece that's no
        /// longer playing (an older generation) are ignored.
        /// </summary>
        private void OnPlayerEvent(Action action)
        {
            var generation = Volatile.Read(ref _playGeneration);
            Dispatcher.BeginInvoke(() =>
            {
                if (_player != null && generation == _playGeneration) action();
            });
        }

        private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isPlaying) Pause();
            else Play();
        }

        private void Play()
        {
            if (_sequence is not { Pieces.Count: > 0 } sequence || _player == null) return;

            // At the end, play from the start again.
            if (_playhead >= sequence.SnapToFrame(sequence.Length)) _playhead = TimeSpan.Zero;
            var index = sequence.IndexAt(_playhead);
            PlayPiece(index, sequence.Pieces[index].ToSource(_playhead));
        }

        /// <summary>
        /// Plays one piece's source from <paramref name="from"/> to the piece's end, using VLC's per-media
        /// <c>:start-time</c>/<c>:stop-time</c> options ("The stream will start/stop at this position (in seconds)").
        /// When it ends, the next piece starts.
        /// </summary>
        private void PlayPiece(int index, TimeSpan from)
        {
            if (_sequence == null || _libVlc == null || _player == null) return;
            var piece = _sequence.Pieces[index];

            _playGeneration++;
            _isPlaying = true;
            _playingIndex = index;
            _clock.Reset(); // runs once VLC reports its first time for this piece
            var media = new Media(_libVlc, new Uri(piece.Source.FilePath));
            media.AddOption(":start-time=" + ConcatList.Seconds(from));
            // Only a backstop: VLC overshoots stop-time by ~0.2 s (tested), so AdvancePlayhead switches pieces.
            media.AddOption(":stop-time=" + ConcatList.Seconds(piece.To));
            var old = _media;
            _media = media;
            _player.Play(media);
            old?.Dispose(); // safe once the player has the new media (LibVLCSharp docs)
            PlayPauseButton.Content = "⏸ Pause";
            _clockTimer.Start();
        }

        private void OnPlaying()
        {
            if (!_isPlaying)
            {
                // Paused before VLC had started: it ignores a pause that early, and the still must stay on top.
                _player?.SetPause(true);
                return;
            }

            // VLC is rendering: drop the still frame that covered the video.
            StillImage.Visibility = Visibility.Collapsed;
            _shown = null;
        }

        private void OnPlayerTimeChanged(long fileMs)
        {
            if (!_isPlaying || _sequence == null) return;
            _clockBase = TimeSpan.FromMilliseconds(fileMs);
            _clock.Restart();
        }

        /// <summary>Moves the playhead while playing, and goes to the next piece when this one's end is reached.</summary>
        private void AdvancePlayhead()
        {
            if (!_isPlaying || _sequence == null || _isScrubbing || !_clock.IsRunning) return;
            var piece = _sequence.Pieces[_playingIndex];
            var source = _clockBase + _clock.Elapsed;
            if (source >= piece.To)
            {
                OnPieceEnded();
                return;
            }
            // Never step back: a report can arrive slightly behind the stopwatch.
            _playhead = Clamp(piece.ToSequence(source), _playhead < piece.Start ? piece.Start : _playhead, piece.End);
            UpdatePlayheadUi();
        }

        private void OnPieceEnded()
        {
            if (!_isPlaying || _sequence == null) return;
            var next = _playingIndex + 1;
            if (next < _sequence.Pieces.Count)
            {
                _playhead = _sequence.Pieces[next].Start;
                PlayPiece(next, _sequence.Pieces[next].From);
                UpdatePlayheadUi();
            }
            else
            {
                _playhead = _sequence.Length;
                Pause();
            }
        }

        /// <summary>Stops playback and shows the exact frame under the playhead.</summary>
        private void Pause()
        {
            if (!_isPlaying) return;
            _isPlaying = false;
            _clockTimer.Stop();
            _playGeneration++;
            _player?.SetPause(true);
            PlayPauseButton.Content = "▶ Play";
            if (_sequence == null) return;
            _playhead = _sequence.SnapToFrame(_playhead);
            UpdatePlayheadUi();
            ShowStill();
        }

        private void Seek(TimeSpan time)
        {
            if (_sequence == null) return;
            time = Clamp(time, TimeSpan.Zero, _sequence.Length);
            if (_isPlaying)
            {
                _playhead = time;
                var index = _sequence.IndexAt(time);
                PlayPiece(index, _sequence.Pieces[index].ToSource(time));
                UpdatePlayheadUi();
                return;
            }

            _playhead = _sequence.SnapToFrame(time);
            UpdatePlayheadUi();
            ShowStill();
        }

        private void SeekToEntry(ClipEntry entry)
        {
            if (_sequence?.Pieces.FirstOrDefault(p => p.Entry == entry) is { } piece)
            {
                Pause();
                Seek(piece.Start);
            }
        }

        private bool _closed;

        /// <summary>
        /// Prepares a clip's scrubbing frames in the background: its keyframes right away, then every frame, one clip
        /// at a time.
        /// </summary>
        private async Task BuildProxyAsync(SourceInfo source)
        {
            if (_proxies.ContainsKey(source.FilePath)) return;
            var proxy = new ScrubProxy(_ffmpegPath, source);
            _proxies[source.FilePath] = proxy;
            try
            {
                await Task.Run(proxy.BuildKeyframesAsync);
                ShowStill();
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException)
            {
                // Scrubbing starts with the full set instead.
            }

            await _proxyQueue.WaitAsync();
            try
            {
                if (_closed) return;
                await Task.Run(proxy.BuildAsync);
                ShowStill();
            }
            catch (OperationCanceledException)
            {
                // The window closed.
            }
            catch (Exception ex)
            {
                // Scrubbing falls back to keyframes, and decodes the exact frame when the playhead rests.
                if (!_closed) PreviewStatusText.Text = ex.Message;
            }
            finally
            {
                _proxyQueue.Release();
            }
        }

        /// <summary>
        /// Shows the frame under the playhead: its proxy at once, then the sharp frame when the playhead rests. Until
        /// the proxy has that frame, sharp frames are decoded one after another instead.
        /// </summary>
        private void ShowStill()
        {
            if (_isPlaying || _sequence is not { Pieces.Count: > 0 } sequence) return;
            var frame = sequence.SnapToFrame(_playhead);
            var piece = sequence.Pieces[sequence.IndexAt(frame)];
            var time = piece.ToSource(frame);
            if (_shown is { Sharp: true } shown && shown.File == piece.Source.FilePath && shown.Time == time) return;

            _settleTimer.Stop();
            if (_proxies.TryGetValue(piece.Source.FilePath, out var proxy) &&
                proxy.TryGet(CutPlanner.FrameIndexAt(piece.Source, time)) is { } prepared)
            {
                SetStill(prepared.Jpeg);
                if (!prepared.IsExact) CurrentClipText.Text += "  (≈ nearest prepared frame)";
                _shown = (piece.Source.FilePath, time, Sharp: false);
                _settleTimer.Start();
            }
            else
            {
                GrabSharpFrame();
            }
        }

        /// <summary>
        /// Decodes the frame under the playhead at full quality. Requests made meanwhile are merged into one. A frame
        /// that's no longer current is still shown if nothing better is (no proxy yet), so dragging always shows
        /// something.
        /// </summary>
        private async void GrabSharpFrame()
        {
            if (_isPlaying) return;
            if (_grabRunning)
            {
                _grabPending = true;
                return;
            }

            _grabRunning = true;
            try
            {
                do
                {
                    _grabPending = false;
                    if (_sequence is not { Pieces.Count: > 0 } sequence) break;
                    var frame = sequence.SnapToFrame(_playhead);
                    var piece = sequence.Pieces[sequence.IndexAt(frame)];
                    var time = piece.ToSource(frame);
                    var bytes = await _frameGrabber.GrabAsync(piece.Source, time, 720);
                    if (_isPlaying || _closed) break;

                    var current = _sequence?.SnapToFrame(_playhead);
                    var isCurrent = _sequence == sequence && current == frame;
                    if (!isCurrent && _shown is { Sharp: false }) continue; // the proxy already shows a newer frame
                    SetStill(bytes);
                    _shown = (piece.Source.FilePath, time, Sharp: isCurrent);
                    if (isCurrent) UpdatePlayheadUi(); // drops the "nearest prepared frame" note
                } while (_grabPending);
            }
            catch (Exception ex)
            {
                PreviewStatusText.Text = $"Can't show this frame: {ex.Message}";
            }
            finally
            {
                _grabRunning = false;
            }
        }

        private void SetStill(byte[] encoded)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(encoded);
            image.EndInit();
            image.Freeze();
            StillImage.Source = image;
            StillImage.Visibility = Visibility.Visible;
        }

        private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingSeekSlider || _lengthUpdating) return;
            Seek(TimeSpan.FromMilliseconds(e.NewValue));
        }

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_player != null) _player.Volume = (int)e.NewValue;
        }

        private void PrevFrameButton_Click(object sender, RoutedEventArgs e) => StepFrame(forward: false);

        private void NextFrameButton_Click(object sender, RoutedEventArgs e) => StepFrame(forward: true);

        private void StepFrame(bool forward)
        {
            if (_sequence == null) return;
            Pause();
            Seek(forward ? _sequence.NextFrame(_playhead) : _sequence.PreviousFrame(_playhead));
        }

        private void PrevKeyframeButton_Click(object sender, RoutedEventArgs e) => StepKeyframe(forward: false);

        private void NextKeyframeButton_Click(object sender, RoutedEventArgs e) => StepKeyframe(forward: true);

        private void StepKeyframe(bool forward)
        {
            if (_sequence == null) return;
            Pause();
            if ((forward ? _sequence.NextKeyframe(_playhead) : _sequence.PreviousKeyframe(_playhead)) is { } k) Seek(k);
        }

        #endregion

        #region Editing

        /// <summary>The piece under the playhead and the source frame shown. Pauses playback first.</summary>
        private bool TryGetCurrent(out SequencePiece piece, out TimeSpan sourceFrame)
        {
            piece = null!;
            sourceFrame = default;
            if (_sequence is not { Pieces.Count: > 0 } sequence) return false;
            Pause();
            var frame = sequence.SnapToFrame(_playhead);
            piece = sequence.Pieces[sequence.IndexAt(frame)];
            sourceFrame = piece.ToSource(frame);
            return true;
        }

        private static string Fmt(TimeSpan time) => TimelineLayout.FormatPreciseTime(time);

        private void SplitButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetCurrent(out var piece, out var frame)) return;
            var entry = piece.Entry;

            // Both halves meet at the split: the exact frame (Precise) or a keyframe (Snap).
            var at = CutPlanner.ResolveStart(piece.Source, entry.Mode, frame);
            if (at <= piece.From || at >= piece.To)
            {
                PreviewStatusText.Text = CutPlanner.UsesPrecise(entry, piece.Source)
                    ? "Can't split on a piece's first frame."
                    : "No keyframe between this piece's start and the playhead to split at losslessly. " +
                      "Move to or past the next tick, or switch this piece to Precise.";
                return;
            }

            // Snap on open-GOP video: the frames before the keyframe are stored after it, so the first half runs up to
            // and including the keyframe (shown once more if both halves are kept).
            var firstEnd = CutPlanner.UsesPrecise(entry, piece.Source) ? at : CutPlanner.SnapEnd(piece.Source, at) ?? at;

            PushUndo();
            var index = _videoFiles.IndexOf(entry);
            _playhead = piece.ToSequence(firstEnd); // the new piece starts here
            _videoFiles[index] = entry.CloneWith(entry.Start, firstEnd);
            _videoFiles.Insert(index + 1, entry.CloneWith(at, entry.End));
            PreviewStatusText.Text = at < frame
                ? $"Split {entry.Name} at {Fmt(at)}: the keyframe before the playhead ({Fmt(frame)}), so nothing is re-encoded."
                : $"Split {entry.Name} at {Fmt(at)}.";
        }

        private void SetStartButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetCurrent(out var piece, out var frame)) return;
            var entry = piece.Entry;

            var start = CutPlanner.ResolveStart(piece.Source, entry.Mode, frame);
            if (start >= piece.To)
            {
                PreviewStatusText.Text = "The start must be before the piece's end.";
                return;
            }
            if (start == piece.From)
            {
                PreviewStatusText.Text = CutPlanner.UsesPrecise(entry, piece.Source)
                    ? "This piece already starts here."
                    : "No keyframe between this piece's start and the playhead. Move to or past the next tick, or switch to Precise.";
                return;
            }

            PushUndo();
            _playhead = piece.Start; // show the piece's new first frame
            entry.Start = start <= piece.Source.StartTime ? null : start;
            PreviewStatusText.Text = start < frame
                ? $"{entry.Name} now starts at {Fmt(start)}: the keyframe before the playhead ({Fmt(frame)}), so nothing is re-encoded."
                : $"{entry.Name} now starts at {Fmt(start)}.";
        }

        private void SetEndButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetCurrent(out var piece, out var frame)) return;
            var entry = piece.Entry;

            // The frame under the playhead is the last one kept.
            var end = CutPlanner.ResolveEnd(piece.Source, entry.Mode, frame);
            var newTo = end ?? piece.Source.End;
            if (newTo <= piece.From)
            {
                PreviewStatusText.Text = "The end must be after the piece's start.";
                return;
            }
            if (newTo >= piece.To)
            {
                PreviewStatusText.Text = CutPlanner.UsesPrecise(entry, piece.Source)
                    ? "This piece already ends here."
                    : "The next keyframe is at or past this piece's end, so a lossless end here keeps the whole piece. Switch to Precise to cut on this frame.";
                return;
            }

            PushUndo();
            _playhead = piece.Start + (newTo - piece.From) - TimeSpan.FromTicks(1); // show the new last frame
            entry.End = end;
            var exact = CutPlanner.FrameAfter(piece.Source, frame);
            PreviewStatusText.Text = newTo > exact
                ? $"{entry.Name} now ends at {Fmt(newTo)}: the next keyframe after the playhead ({Fmt(frame)}), so nothing is re-encoded."
                : $"{entry.Name} now ends after {Fmt(frame)}.";
        }

        private void DeletePieceButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetCurrent(out var piece, out _)) return;
            PushUndo();
            _playhead = piece.Start; // the next piece moves up to here
            _videoFiles.Remove(piece.Entry);
            PreviewStatusText.Text = $"Deleted a {Fmt(piece.Length)} piece of {piece.Entry.Name}.";
        }

        private void ResetCutButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetCurrent(out var piece, out var frame)) return;
            if (!piece.Entry.IsTrimmed) return;
            PushUndo();
            _playhead = piece.Start + (frame - piece.Source.StartTime); // stay on the same source frame
            _restoring = true;
            piece.Entry.Start = null;
            _restoring = false;
            piece.Entry.End = null;
            PreviewStatusText.Text = $"{piece.Entry.Name}: trims removed from this piece.";
        }

        private void CutModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_updatingRadios || !TryGetCurrent(out var piece, out _)) return;
            var entry = piece.Entry;
            var source = piece.Source;

            var mode = PreciseRadio.IsChecked == true ? CutMode.Precise : CutMode.Snap;
            if (entry.Mode == mode) return;
            PushUndo();
            _restoring = true; // one rebuild at the end
            entry.Mode = mode;
            if (mode == CutMode.Snap)
            {
                // Make existing cut points lossless: the start moves back, the end forward.
                if (entry.Start is { } start)
                {
                    var snapped = CutPlanner.SnapStart(source, start);
                    entry.Start = snapped > source.StartTime ? snapped : null;
                }
                if (entry.End is { } end) entry.End = CutPlanner.SnapEnd(source, end);
            }
            _restoring = false;
            _playhead = piece.Start;
            RebuildSequence();
            PreviewStatusText.Text = mode == CutMode.Snap
                ? $"{entry.Name}: Snap. Cut points are on keyframes; nothing will be re-encoded."
                : $"{entry.Name}: Precise. New cut points go on the exact frame.";
        }

        private void PushUndo()
        {
            _undo.Push((_videoFiles.Select(e => (e.FilePath, e.Start, e.End, e.Mode)).ToList(), _playhead));
            UpdateActionButtons();
        }

        private void UndoButton_Click(object sender, RoutedEventArgs e) => Undo();

        private void Undo()
        {
            if (_undo.Count == 0) return;
            Pause();
            var (entries, playhead) = _undo.Pop();
            _restoring = true;
            _videoFiles.Clear();
            foreach (var (path, start, end, mode) in entries)
                _videoFiles.Add(new ClipEntry(path) { Start = start, End = end, Mode = mode });
            _restoring = false;
            _playhead = playhead;
            ProbeNewSources();
            RebuildSequence();
            PreviewStatusText.Text = "Undone.";
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            switch (e.Key)
            {
                case var _ when _isCombining: return;
                case Key.Space: PlayPauseButton_Click(this, e); break;
                case Key.Left when shift: StepKeyframe(forward: false); break;
                case Key.Right when shift: StepKeyframe(forward: true); break;
                case Key.Left: StepFrame(forward: false); break;
                case Key.Right: StepFrame(forward: true); break;
                case Key.S when !ctrl: SplitButton_Click(this, e); break;
                case Key.I: SetStartButton_Click(this, e); break;
                case Key.O: SetEndButton_Click(this, e); break;
                case Key.Delete: DeletePieceButton_Click(this, e); break;
                case Key.Z when ctrl: Undo(); break;
                default: return;
            }
            e.Handled = true;
        }

        private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
            value < min ? min : value > max ? max : value;

        #endregion
    }
}
