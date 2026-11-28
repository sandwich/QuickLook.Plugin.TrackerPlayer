using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace QuickLook.Plugin.TrackerPlayer
{
    public sealed class PlayerPanel : Grid, IDisposable
    {
        static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE));
        static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
        static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7));
        static readonly FontFamily Mono = new FontFamily("Cascadia Mono, Consolas, Courier New");

        static PlayerPanel() { Fg.Freeze(); Dim.Freeze(); Accent.Freeze(); }

        readonly TextBlock title = new TextBlock(), info = new TextBlock(), pos = new TextBlock(), time = new TextBlock();
        readonly Slider seek = new Slider();
        readonly Button playBtn = new Button();
        readonly CheckBox loopBox = new CheckBox();
        readonly TextBox samples = new TextBox();
        readonly ComboBox subSongBox = new ComboBox();
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };

        CancellationTokenSource cts;
        Module module;
        List<SubSong> subSongs;
        Renderer renderer;
        WaveOutPlayer player;
        bool dragging, disposed, switchingSubSong;

        public PlayerPanel()
        {
            Margin = new Thickness(16, 8, 16, 12);
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            title.FontSize = 20; title.Foreground = Fg; title.TextTrimming = TextTrimming.CharacterEllipsis;
            info.Foreground = Dim; info.Margin = new Thickness(0, 2, 0, 10); info.TextWrapping = TextWrapping.Wrap;
            Add(title, 0); Add(info, 1);

            var transport = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            playBtn.Content = "Pause"; playBtn.MinWidth = 72; playBtn.Padding = new Thickness(8, 3, 8, 3);
            playBtn.Click += (s, e) => TogglePlay();
            loopBox.Content = "Loop"; loopBox.Foreground = Fg; loopBox.VerticalAlignment = VerticalAlignment.Center;
            loopBox.Margin = new Thickness(10, 0, 10, 0);
            loopBox.Checked += (s, e) => { if (player != null) player.Loop = true; };
            loopBox.Unchecked += (s, e) => { if (player != null) player.Loop = false; };
            time.Foreground = Fg; time.FontFamily = Mono; time.VerticalAlignment = VerticalAlignment.Center;
            time.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(playBtn, Dock.Left); DockPanel.SetDock(loopBox, Dock.Left); DockPanel.SetDock(time, Dock.Right);
            seek.VerticalAlignment = VerticalAlignment.Center; seek.IsMoveToPointEnabled = true; seek.Minimum = 0; seek.Maximum = 1;
            // Any press on the bar (track click or thumb drag) stops the position timer from moving
            // the slider until the button is released; then seek once to wherever it ended up.
            // handledEventsToo: Slider's IsMoveToPointEnabled handler marks track clicks as handled.
            seek.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((s, e) => dragging = true), true);
            seek.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((s, e) => { if (dragging) { dragging = false; DoSeek(); } }), true);
            seek.LostMouseCapture += (s, e) => { if (dragging && Mouse.LeftButton != MouseButtonState.Pressed) { dragging = false; DoSeek(); } };
            transport.Children.Add(playBtn); transport.Children.Add(loopBox); transport.Children.Add(time); transport.Children.Add(seek);
            Add(transport, 2);

            var posRow = new DockPanel { Margin = new Thickness(0, 4, 0, 8) };
            subSongBox.Visibility = Visibility.Collapsed;
            subSongBox.Margin = new Thickness(8, 0, 0, 0);
            subSongBox.VerticalAlignment = VerticalAlignment.Center;
            subSongBox.MinWidth = 150;
            subSongBox.SelectionChanged += (s, e) => { if (!switchingSubSong && subSongBox.SelectedIndex >= 0) PlaySubSong(subSongBox.SelectedIndex); };
            DockPanel.SetDock(subSongBox, Dock.Right);
            pos.Foreground = Accent; pos.FontFamily = Mono; pos.VerticalAlignment = VerticalAlignment.Center;
            posRow.Children.Add(subSongBox);
            posRow.Children.Add(pos);
            Add(posRow, 3);

            samples.IsReadOnly = true; samples.FontFamily = Mono; samples.FontSize = 12;
            samples.Background = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)); samples.Foreground = Fg;
            samples.BorderThickness = new Thickness(0); samples.Padding = new Thickness(6);
            samples.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            samples.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            Add(samples, 4);

            timer.Tick += (s, e) => UpdateUi();
        }

        void Add(UIElement e, int row) { SetRow(e, row); Children.Add(e); }

        public void ShowError(string msg)
        {
            title.Text = "Unable to play";
            info.Text = msg;
            playBtn.IsEnabled = false; seek.IsEnabled = false;
        }

        public void Start(Module m)
        {
            module = m;
            title.Text = string.IsNullOrWhiteSpace(m.Title) ? "(untitled)" : m.Title;
            int used = 0;
            foreach (var s in m.Samples) if (s.Data.Length > 0) used++;
            info.Text = $"{m.FormatName} · {m.Channels} channels · " + (m.Instruments != null ? $"{m.Instruments.Count} instruments · " : "") + $"{used} samples · {m.Orders.Count} orders · {m.Patterns.Count} patterns"
                        + (!string.IsNullOrWhiteSpace(m.Tracker) && m.Format != ModuleFormat.Mod ? $" · {m.Tracker}" : "");

            var sb = new System.Text.StringBuilder();
            if (!string.IsNullOrWhiteSpace(m.Message))
            {
                sb.AppendLine(m.Message.TrimEnd());
                sb.AppendLine();
            }
            if (m.Instruments != null)
            {
                for (int i = 0; i < m.Instruments.Count; i++)
                {
                    var ins = m.Instruments[i];
                    if (string.IsNullOrWhiteSpace(ins.Name)) continue;
                    sb.AppendLine($"{i + 1,2:D2}  {ins.Name}");
                }
                bool any = false;
                foreach (var s in m.Samples) if (!string.IsNullOrWhiteSpace(s.Name)) { any = true; break; }
                if (any && m.IsIt)
                {
                    sb.AppendLine();
                    sb.AppendLine("Samples:");
                    for (int i = 0; i < m.Samples.Count; i++)
                        if (!string.IsNullOrWhiteSpace(m.Samples[i].Name)) sb.AppendLine($"{i + 1,2:D2}  {m.Samples[i].Name}");
                }
            }
            else
            {
                for (int i = 0; i < m.Samples.Count; i++)
                {
                    var s = m.Samples[i];
                    if (s.Data.Length == 0 && string.IsNullOrWhiteSpace(s.Name)) continue;
                    sb.AppendLine($"{i + 1,2:D2}  {s.Name}");
                }
            }
            samples.Text = sb.ToString().TrimEnd();

            subSongs = Renderer.FindSubSongs(m);
            if (subSongs.Count > 1)
            {
                switchingSubSong = true;
                subSongBox.Items.Clear();
                for (int i = 0; i < subSongs.Count; i++)
                    subSongBox.Items.Add($"Sub-song {i + 1}/{subSongs.Count} (ord {subSongs[i].StartOrder:D2})");
                subSongBox.SelectedIndex = 0;
                switchingSubSong = false;
                subSongBox.Visibility = Visibility.Visible;
            }
            else
            {
                subSongBox.Visibility = Visibility.Collapsed;
            }
            PlaySubSong(0);
        }

        void PlaySubSong(int index)
        {
            if (module == null || subSongs == null || index < 0 || index >= subSongs.Count) return;
            timer.Stop();
            cts?.Cancel();
            cts?.Dispose();
            cts = new CancellationTokenSource();
            try { player?.Dispose(); } catch { }
            player = null;

            renderer = new Renderer(module, subSongs[index].StartOrder);
            var r = renderer;
            var token = cts.Token;
            Task.Factory.StartNew(() => r.Run(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                player = new WaveOutPlayer(renderer) { Loop = loopBox.IsChecked == true };
            }
            catch (Exception ex)
            {
                cts.Cancel();
                ShowError(ex.Message);
                return;
            }
            seek.Value = 0;
            timer.Start();
            UpdateUi();
        }

        void TogglePlay()
        {
            if (player == null) return;
            if (player.Paused) player.Resume(); else player.Pause();
            UpdateUi();
        }

        void DoSeek()
        {
            if (player == null || renderer == null) return;
            int total = renderer.FramesAvailable;
            player.Seek((int)(seek.Value * total));
        }

        static string Fmt(double seconds)
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
            return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
        }

        void UpdateUi()
        {
            if (player == null || disposed) return;
            int played = player.PlayedFrame;
            int total = renderer.FramesAvailable;
            string totalStr = renderer.Done ? Fmt(total / (double)Renderer.Rate) : Fmt(total / (double)Renderer.Rate) + "+";
            time.Text = $"{Fmt(played / (double)Renderer.Rate)} / {totalStr}";
            if (!dragging && total > 0) seek.Value = Math.Min(1, played / (double)total);
            var mark = renderer.MarkAt(played);
            pos.Text = $"Order {mark.OrderIndex:D3}/{Math.Max(0, module.Orders.Count - 1):D3}   Pattern {mark.Pattern:D2}   Row {mark.Row:D2}"
                       + (renderer.Done ? "" : "   rendering…");
            playBtn.Content = player.Paused ? "Play" : "Pause";
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop();
            cts?.Cancel();
            try { player?.Dispose(); } catch { }
            player = null;
            cts?.Dispose();
            cts = null;
        }
    }
}
