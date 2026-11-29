using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace VideoCombinerGUI
{
    public partial class MainWindow : Window
    {
        private readonly VideoCombiner _videoCombiner;
        private static readonly string[] ValidVideoExtensions = { ".mp4", ".avi", ".mkv", ".webm", ".mov" };
        private readonly ObservableCollection<string> _videoFiles;

        // Preview
        private readonly PreviewService _previewService;
        private LibVLC? _libVlc;
        private MediaPlayer? _player;
        private Media? _media;
        private CancellationTokenSource? _previewCts;
        private Task? _previewBuildTask;
        private IReadOnlyList<ClipSegment> _segments = [];
        private readonly List<Border> _segmentViews = new();
        private bool _isCombining;
        private bool _isBuildingPreview;
        private bool _isSeekDragging;
        private bool _updatingSeekSlider;
        private long? _pendingSeekMs;
        private long _lengthMs;

        private static readonly Brush[] SegmentBrushes =
        {
            new SolidColorBrush(Color.FromRgb(0xD6, 0xE4, 0xF0)),
            new SolidColorBrush(Color.FromRgb(0xE2, 0xEC, 0xD6)),
        };
        private static readonly Brush SegmentBorderBrush = new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0));
        private static readonly Brush CurrentSegmentBorderBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x78, 0xD2));

        public MainWindow()
        {
            InitializeComponent();

            var ffmpegPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "external", "ffmpeg.exe");
            _videoCombiner = new VideoCombiner(ffmpegPath);
            _videoCombiner.ProcessingProgressChanged += OnProcessingProgressChanged;

            _videoFiles = new ObservableCollection<string>();
            VideoListBox.ItemsSource = _videoFiles;
            _videoFiles.CollectionChanged += (s, e) => UpdateButtonStates();
            _videoFiles.CollectionChanged += (s, e) => InvalidatePreview();

            _previewService = new PreviewService(ffmpegPath);
            _previewService.ProgressChanged += OnPreviewProgressChanged;

            VideoListBox.AllowDrop = true;
            VideoListBox.Drop += VideoListBox_Drop;
            VideoListBox.SelectionChanged += VideoListBox_SelectionChanged;
            CombineButton.Click += CombineButton_Click;

            Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;
        }

        private async void CombineButton_Click(object sender, RoutedEventArgs e)
        {
            if (VideoListBox.Items.Count == 0)
            {
                MessageBox.Show("No videos selected for combining.", "Warning", MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var defaultExtension = OutputFormat.GetDefaultExtension(_videoFiles);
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
                UpdateActionButtons();
                List<string> videoFiles = _videoFiles.ToList();

                await _videoCombiner.CombineVideosAsync(videoFiles, outputFileName);

                MessageBox.Show("Videos combined successfully!", "Success", MessageBoxButton.OK,
                    MessageBoxImage.Information);
                _videoFiles.Clear();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"An error occurred: {ex.Message}", "Error", MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                _isCombining = false;
                UpdateActionButtons();
                ResetProgressBar();
            }
        }

        private void VideoListBox_Drop(object sender, DragEventArgs e)
        {
            // Handle file drops (external files)
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null) return;

                foreach (var file in files.Where(IsValidVideoFile))
                {
                    if (!_videoFiles.Contains(file))
                    {
                        _videoFiles.Add(file);
                    }
                }
                UpdateButtonStates();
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
                if (item != null && item.Content is string)
                {
                    listBox.SelectedItem = item.Content;
                    
                    // Start drag operation
                    var dragData = new DataObject(typeof(string), item.Content as string);
                    DragDrop.DoDragDrop(listBox, dragData, DragDropEffects.Move);
                }
            }
        }

        private void VideoListBox_DragOver(object sender, DragEventArgs e)
        {
            // Allow drop if it's a file drop or if we're dragging a string internally
            if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(typeof(string)))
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
            if (e.Data.GetDataPresent(typeof(string)) && sender is ListBox listBox)
            {
                var draggedContent = e.Data.GetData(typeof(string)) as string;
                if (draggedContent == null) return;

                var targetItem = FindAncestor<ListBoxItem>((DependencyObject)e.OriginalSource);
                if (targetItem == null)
                {
                    // Dropped on empty space, do nothing
                    return;
                }

                var targetContent = targetItem.Content as string;
                if (targetContent == null || targetContent == draggedContent)
                {
                    return;
                }

                var draggedIndex = _videoFiles.IndexOf(draggedContent);
                var targetIndex = _videoFiles.IndexOf(targetContent);

                if (draggedIndex >= 0 && targetIndex >= 0 && draggedIndex != targetIndex)
                {
                    _videoFiles.RemoveAt(draggedIndex);
                    // Adjust target index if item was removed before it
                    if (draggedIndex < targetIndex)
                        targetIndex--;
                    _videoFiles.Insert(targetIndex, draggedContent);
                    VideoListBox.SelectedItem = draggedContent;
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
                current = System.Windows.Media.VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private void MoveUpButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string filePath)
            {
                var index = _videoFiles.IndexOf(filePath);
                if (index > 0)
                {
                    _videoFiles.RemoveAt(index);
                    _videoFiles.Insert(index - 1, filePath);
                    VideoListBox.SelectedItem = filePath;
                    UpdateButtonStates();
                }
            }
        }

        private void MoveDownButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string filePath)
            {
                var index = _videoFiles.IndexOf(filePath);
                if (index >= 0 && index < _videoFiles.Count - 1)
                {
                    _videoFiles.RemoveAt(index);
                    _videoFiles.Insert(index + 1, filePath);
                    VideoListBox.SelectedItem = filePath;
                    UpdateButtonStates();
                }
            }
        }

        private void RemoveButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string filePath)
            {
                _videoFiles.Remove(filePath);
                UpdateButtonStates();
            }
        }

        private void VideoListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateButtonStates();
        }

        private void UpdateButtonStates()
        {
            // Update button states for all items
            Dispatcher.BeginInvoke(new Action(() =>
            {
                for (int i = 0; i < VideoListBox.Items.Count; i++)
                {
                    var container = VideoListBox.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
                    if (container != null)
                    {
                        var grid = System.Windows.Media.VisualTreeHelper.GetChild(container, 0) as Grid;
                        if (grid != null && grid.Children.Count >= 3)
                        {
                            var upButton = grid.Children[0] as Button;
                            var downButton = grid.Children[1] as Button;

                            if (upButton != null)
                                upButton.IsEnabled = i > 0;
                            if (downButton != null)
                                downButton.IsEnabled = i < VideoListBox.Items.Count - 1;
                        }
                    }
                }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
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

        #region Preview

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
                PreviewStatusText.Text = $"Preview unavailable: {ex.Message}";
                return;
            }

            _player = new MediaPlayer(_libVlc) { Volume = (int)VolumeSlider.Value };
            _player.LengthChanged += (_, args) => OnUi(() => OnLengthChanged(args.Length));
            _player.TimeChanged += (_, args) => OnUi(() => OnPlayerTimeChanged(args.Time));
            _player.Playing += (_, _) => OnUi(OnPlaying);
            _player.Paused += (_, _) => OnUi(() => PlayPauseButton.Content = "▶ Play");
            _player.Stopped += (_, _) => OnUi(() => PlayPauseButton.Content = "▶ Play");
            _player.EndReached += (_, _) => OnUi(OnEndReached);
            _player.EncounteredError += (_, _) => OnUi(() => PreviewStatusText.Text = "Playback error.");
            PreviewVideoView.MediaPlayer = _player;

            UpdateActionButtons();
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            _previewCts?.Cancel();
            ReleaseMedia();
            PreviewVideoView.MediaPlayer = null;
            _player?.Dispose();
            _player = null;
            _libVlc?.Dispose();
            _libVlc = null;
            _previewService.Dispose();
        }

        /// <summary>
        /// LibVLC raises events on its own threads, and calling back into LibVLC from them can freeze the app
        /// (LibVLCSharp best practices), so all handling moves to the UI thread. It must be BeginInvoke, never
        /// Invoke: <see cref="MediaPlayer.Stop"/> on the UI thread blocks until VLC's threads join, so a VLC thread
        /// waiting synchronously on the dispatcher would deadlock.
        /// </summary>
        private void OnUi(Action action)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_player != null) action();
            });
        }

        private async void BuildPreviewButton_Click(object sender, RoutedEventArgs e)
        {
            // Builds share one VideoCombiner, so let a cancelled build finish before starting another.
            if (_previewBuildTask is { IsCompleted: false } previous)
            {
                _previewCts?.Cancel();
                try { await previous; } catch { /* reported by that build */ }
            }

            _previewBuildTask = BuildPreviewAsync();
            await _previewBuildTask;
        }

        private async Task BuildPreviewAsync()
        {
            if (_libVlc == null || _player == null || _videoFiles.Count == 0) return;

            var cts = new CancellationTokenSource();
            _previewCts = cts;

            // Release the old preview so its file can be deleted.
            ReleaseMedia();
            ClearTimeline();
            _isBuildingPreview = true;
            UpdateActionButtons();
            PreviewStatusText.Text = "Building preview…";

            try
            {
                var (path, segments) = await _previewService.BuildAsync(_videoFiles.ToList(), cts.Token);

                // Until the player reports the file's length, scale the slider by the probed total.
                var total = segments.Aggregate(TimeSpan.Zero, (sum, seg) => sum + seg.Duration);
                _lengthMs = (long)total.TotalMilliseconds;
                SeekSlider.Maximum = Math.Max(1, _lengthMs);
                UpdateTimeDisplay(0);

                _segments = segments;
                RenderClipStrip();
                _media = new Media(_libVlc, new Uri(path));
                _player.Play(_media);

                PreviewStatusText.Text =
                    $"Preview: {segments.Count} clip{(segments.Count == 1 ? "" : "s")}, {PreviewTimeline.FormatTime(total)}";
            }
            catch (OperationCanceledException)
            {
                // The list changed or the window closed; whoever cancelled has updated the status.
            }
            catch (Exception ex)
            {
                PreviewStatusText.Text = "Preview failed.";
                MessageBox.Show($"Couldn't build the preview: {ex.Message}", "Preview Error", MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                if (_previewCts == cts) _previewCts = null;
                cts.Dispose();
                _isBuildingPreview = false;
                UpdateActionButtons();
            }
        }

        private void OnPreviewProgressChanged(double progress)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isBuildingPreview && _previewCts is { IsCancellationRequested: false })
                    PreviewStatusText.Text = $"Building preview… {Math.Min(progress, 100):F0}%";
            });
        }

        /// <summary>
        /// The clip list changed, so the preview no longer matches it: stop any build, then unload and delete
        /// the preview.
        /// </summary>
        private void InvalidatePreview()
        {
            var hadPreview = _media != null || _isBuildingPreview;
            _previewCts?.Cancel();
            ReleaseMedia();
            ClearTimeline();

            PreviewStatusText.Text = _videoFiles.Count == 0
                ? "Add videos, then click Build Preview."
                : hadPreview
                    ? "The list changed. Click Build Preview to see the new order."
                    : "Click Build Preview to see the combined video.";
            UpdateActionButtons();
        }

        private void ReleaseMedia()
        {
            _pendingSeekMs = null;
            if (_player != null)
            {
                _player.Stop();
                _player.Media = null;
            }
            _media?.Dispose();
            _media = null;
            _previewService.Cleanup();
        }

        private void ClearTimeline()
        {
            _segments = [];
            _lengthMs = 0;
            RenderClipStrip();
            SetSeekSlider(0);
            SeekSlider.Maximum = 1;
            TimeText.Text = "00:00 / 00:00";
            CurrentClipText.Text = "";
            PlayPauseButton.Content = "▶ Play";
        }

        private void RenderClipStrip()
        {
            ClipStrip.Children.Clear();
            _segmentViews.Clear();

            for (var i = 0; i < _segments.Count; i++)
            {
                var segment = _segments[i];
                var view = new Border
                {
                    Background = SegmentBrushes[i % SegmentBrushes.Length],
                    BorderBrush = SegmentBorderBrush,
                    BorderThickness = new Thickness(1),
                    Height = ClipStrip.Height,
                    Cursor = Cursors.Hand,
                    ToolTip = $"{i + 1}. {segment.Name}\n" +
                              $"{PreviewTimeline.FormatTime(segment.Start)} – {PreviewTimeline.FormatTime(segment.End)}" +
                              $" ({segment.DurationText})",
                    Child = new TextBlock
                    {
                        Text = $"{i + 1}. {segment.Name}",
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(4, 0, 4, 0),
                    },
                };
                view.MouseLeftButtonUp += (_, _) => Seek((long)segment.Start.TotalMilliseconds);
                ClipStrip.Children.Add(view);
                _segmentViews.Add(view);
            }

            LayoutClipStrip();
        }

        /// <summary>
        /// Places each clip on the same scale and pixel range the seek slider uses, so a clip's left edge sits
        /// exactly where the slider thumb is when playback reaches that clip.
        /// </summary>
        private void LayoutClipStrip()
        {
            if (_segmentViews.Count == 0) return;

            var (trackLeft, trackWidth) = GetSeekTrackRange();
            var scale = TimeSpan.FromMilliseconds(SeekSlider.Maximum);
            for (var i = 0; i < _segmentViews.Count; i++)
            {
                var (left, width) = PreviewTimeline.Place(_segments[i], scale, trackLeft, trackWidth);
                Canvas.SetLeft(_segmentViews[i], left);
                _segmentViews[i].Width = Math.Max(0, width - 1); // 1px gap between clips
            }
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

        private void ClipStrip_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutClipStrip();

        private void OnLengthChanged(long lengthMs)
        {
            _lengthMs = lengthMs;
            SeekSlider.Maximum = Math.Max(1, lengthMs);
            LayoutClipStrip();
            UpdateTimeDisplay((long)SeekSlider.Value);
        }

        private void OnPlayerTimeChanged(long timeMs)
        {
            if (_isSeekDragging || _pendingSeekMs != null) return;
            SetSeekSlider(timeMs);
            UpdateTimeDisplay(timeMs);
        }

        private void OnPlaying()
        {
            PlayPauseButton.Content = "⏸ Pause";
            if (_pendingSeekMs is long pending && _player != null)
            {
                _pendingSeekMs = null;
                _player.Time = pending;
            }
        }

        private void OnEndReached()
        {
            PlayPauseButton.Content = "▶ Play";
            SetSeekSlider(_lengthMs);
            UpdateTimeDisplay(_lengthMs);
        }

        private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_player == null || _media == null) return;

            if (_player.IsPlaying)
            {
                _player.Pause();
            }
            else if (_player.State is VLCState.Ended or VLCState.Stopped or VLCState.Error)
            {
                // A finished player has to be restarted rather than resumed.
                _player.Stop();
                _player.Play();
            }
            else
            {
                _player.Play();
            }
        }

        private void Seek(long timeMs)
        {
            if (_player == null || _media == null) return;
            timeMs = Math.Clamp(timeMs, 0, Math.Max(0, _lengthMs - 1));

            SetSeekSlider(timeMs);
            UpdateTimeDisplay(timeMs);

            if (_player.State is VLCState.Ended or VLCState.Stopped or VLCState.Error or VLCState.NothingSpecial)
            {
                // Seeking only works on loaded media: restart playback and seek once it's playing.
                _pendingSeekMs = timeMs;
                _player.Stop();
                _player.Play();
            }
            else
            {
                _player.Time = timeMs;
            }
        }

        private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingSeekSlider) return;

            if (_isSeekDragging)
                UpdateTimeDisplay((long)e.NewValue); // seek when the drag ends
            else
                Seek((long)e.NewValue); // a click on the track
        }

        private void SeekSlider_DragStarted(object sender, DragStartedEventArgs e) => _isSeekDragging = true;

        private void SeekSlider_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            _isSeekDragging = false;
            Seek((long)SeekSlider.Value);
        }

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_player != null) _player.Volume = (int)e.NewValue;
        }

        private void SetSeekSlider(long timeMs)
        {
            _updatingSeekSlider = true;
            SeekSlider.Value = timeMs;
            _updatingSeekSlider = false;
        }

        private void UpdateTimeDisplay(long timeMs)
        {
            var time = TimeSpan.FromMilliseconds(timeMs);
            TimeText.Text = $"{PreviewTimeline.FormatTime(time)} / " +
                            $"{PreviewTimeline.FormatTime(TimeSpan.FromMilliseconds(_lengthMs))}";

            var index = PreviewTimeline.IndexAt(_segments, time);
            CurrentClipText.Text = index >= 0 ? $"Clip {index + 1}/{_segments.Count}: {_segments[index].Name}" : "";
            for (var i = 0; i < _segmentViews.Count; i++)
            {
                _segmentViews[i].BorderBrush = i == index ? CurrentSegmentBorderBrush : SegmentBorderBrush;
                _segmentViews[i].BorderThickness = new Thickness(i == index ? 2 : 1);
            }
        }

        private void UpdateActionButtons()
        {
            CombineButton.IsEnabled = !_isCombining && !_isBuildingPreview;
            BuildPreviewButton.IsEnabled = !_isCombining && !_isBuildingPreview && _libVlc != null &&
                                           _videoFiles.Count > 0;
            PlayPauseButton.IsEnabled = _media != null;
            SeekSlider.IsEnabled = _media != null;
        }

        #endregion
    }
}