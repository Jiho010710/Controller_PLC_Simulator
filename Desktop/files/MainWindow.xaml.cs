using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

// Alias — WinForms / WPF 충돌 방지
using WpfBrushes    = System.Windows.Media.Brushes;
using WpfColor      = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfApp        = System.Windows.Application;
using WpfClipboard  = System.Windows.Clipboard;
using WpfMsgBox     = System.Windows.MessageBox;
using WpfRadioBtn   = System.Windows.Controls.RadioButton;
using WpfComboBox   = System.Windows.Controls.ComboBox;
using WpfComboItem  = System.Windows.Controls.ComboBoxItem;
using WF            = System.Windows.Forms;

namespace ImageSimulator
{
    public partial class MainWindow : Window
    {
        // ── Engine & Data ────────────────────────────────────────────────
        private readonly SimulatorEngine                _engine   = new();
        private readonly ObservableCollection<LogEntry> _allLogs  = new();
        private readonly ObservableCollection<CameraProfile> _cameras = new();
        private readonly List<double>                   _speedHistory = new();
        private const int SpeedHistoryMax = 120;

        // ── Constructor ─────────────────────────────────────────────────
        public MainWindow()
        {
            InitializeComponent();

            LstCameras.ItemsSource = _cameras;

            _engine.LogEmitted   += OnLog;
            _engine.StatsUpdated += OnStats;
            _engine.StateChanged += OnState;

            RefreshProfiles();
            UpdateCamCount();

            // Initial slider labels
            LblBatch.Text    = $"{(int)SldrBatch.Value}";
            LblInterval.Text = FormatInterval((int)SldrInterval.Value);
            LblError.Text    = $"{SldrError.Value:F1} %";
        }

        // ════════════════════════════════════════════════════════════════
        //  WINDOW CHROME
        // ════════════════════════════════════════════════════════════════
        private void Window_MouseLeftButtonDown(object s, System.Windows.Input.MouseButtonEventArgs e)
            => DragMove();
        private void BtnMin_Click(object s, RoutedEventArgs e)   => WindowState = WindowState.Minimized;
        private void BtnMax_Click(object s, RoutedEventArgs e)
            => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        private void BtnClose_Click(object s, RoutedEventArgs e)
        {
            _ = _engine.StopAsync();
            WpfApp.Current.Shutdown();
        }

        // ════════════════════════════════════════════════════════════════
        //  TAB NAVIGATION
        // ════════════════════════════════════════════════════════════════
        private readonly string[] _tabNames = { "소스 / 경로", "생성 제어", "멀티 카메라", "CELLID / PLC 변환", "스케줄 / 프로파일", "CSV 리플레이", "🔀 MERGE", "🏭 PLC 시뮬레이터" };

        private void TabBtn_Checked(object sender, RoutedEventArgs e)
        {
            if (Tab1 == null) return;
            StackPanel[] tabs = { Tab1, Tab2, Tab3, Tab4, Tab5, Tab6, Tab7, Tab8 };
            WpfRadioBtn[] btns = { TabBtn1, TabBtn2, TabBtn3, TabBtn4, TabBtn5, TabBtn6, TabBtn7, TabBtn8 };
            int idx = Array.IndexOf(btns, sender as WpfRadioBtn);
            if (idx < 0) return;
            for (int i = 0; i < tabs.Length; i++)
                tabs[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
            TabHeaderText.Text = _tabNames[idx];
        }

        // ════════════════════════════════════════════════════════════════
        //  TAB 1 — SOURCE / OUTPUT
        // ════════════════════════════════════════════════════════════════
        private void BtnBrowseSource_Click(object s, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title  = "소스 이미지 선택",
                Filter = "이미지 파일|*.jpg;*.jpeg;*.png;*.bmp;*.tiff;*.tif;*.webp|모든 파일|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            TxtSourceFile.Text = dlg.FileName;

            // 썸네일
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource         = new Uri(dlg.FileName);
                bi.DecodePixelHeight = 200;
                bi.CacheOption       = BitmapCacheOption.OnLoad;
                bi.EndInit();
                ImgPreview.Source  = bi;
                ThumbBorder.Visibility = Visibility.Visible;

                // 확장자 자동 선택
                string ext = System.IO.Path.GetExtension(dlg.FileName).TrimStart('.').ToLower();
                foreach (ComboBoxItem item in CmbExt.Items)
                    if (item.Content?.ToString()?.ToLower() == ext)
                    { CmbExt.SelectedItem = item; break; }
            }
            catch { ThumbBorder.Visibility = Visibility.Collapsed; }
        }

        private void BtnBrowseOutput_Click(object s, RoutedEventArgs e)
        {
            using var dlg = new WF.FolderBrowserDialog { Description = "주 출력 폴더 선택" };
            if (dlg.ShowDialog() == WF.DialogResult.OK)
                TxtOutputDir.Text = dlg.SelectedPath;
        }

        private void BtnOpenOutput_Click(object s, RoutedEventArgs e)
        {
            string p = TxtOutputDir.Text;
            if (Directory.Exists(p))
                Process.Start("explorer.exe", p);
            else
                Notify("폴더가 존재하지 않습니다.");
        }

        // ════════════════════════════════════════════════════════════════
        //  TAB 2 — GENERATION CONTROL
        // ════════════════════════════════════════════════════════════════
        private void SldrBatch_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
            => LblBatch.Text = $"{(int)SldrBatch.Value}";

        private void SldrInterval_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
            => LblInterval.Text = FormatInterval((int)SldrInterval.Value);

        private void SldrError_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
        {
            double v = SldrError.Value;
            LblError.Text     = $"{v:F1} %";
            LblError.Foreground = v > 0
                ? new SolidColorBrush(WpfColor.FromRgb(0xD2, 0x99, 0x22))
                : new SolidColorBrush(WpfColor.FromRgb(0x8B, 0x94, 0x9E));
        }

        private void BtnPreset_Click(object s, RoutedEventArgs e)
        {
            if (s is System.Windows.Controls.Button btn && int.TryParse(btn.Tag?.ToString(), out int ms))
                SldrInterval.Value = Math.Clamp(ms, 50, 30000);
        }

        private void ChkCleanup_Changed(object s, RoutedEventArgs e)
            => CleanupPanel.IsEnabled = ChkCleanup.IsChecked == true;

        // ════════════════════════════════════════════════════════════════
        //  TAB 3 — MULTI CAMERA
        // ════════════════════════════════════════════════════════════════
        private void BtnBrowseCamDir_Click(object s, RoutedEventArgs e)
        {
            using var dlg = new WF.FolderBrowserDialog { Description = "카메라 출력 폴더 선택" };
            if (dlg.ShowDialog() == WF.DialogResult.OK)
                TxtCamDir.Text = dlg.SelectedPath;
        }

        private void BtnAddCam_Click(object s, RoutedEventArgs e)
        {
            string name = TxtCamName.Text.Trim();
            string dir  = TxtCamDir.Text.Trim();
            if (string.IsNullOrEmpty(name)) { Notify("카메라 이름을 입력하세요."); return; }
            if (string.IsNullOrEmpty(dir))  { Notify("출력 경로를 선택하세요."); return; }

            _cameras.Add(new CameraProfile
            {
                Name            = name,
                OutputDirectory = dir,
                FilePrefix      = TxtCamPrefix.Text.Trim(),
                Enabled         = true
            });

            TxtCamName.Text   = $"CAM{_cameras.Count + 1}";
            TxtCamDir.Text    = "폴더를 선택하세요...";
            TxtCamPrefix.Text = "";
            UpdateCamCount();
        }

        private void BtnRemoveCam_Click(object s, RoutedEventArgs e)
        {
            if (s is System.Windows.Controls.Button btn && btn.Tag is CameraProfile cam)
            {
                _cameras.Remove(cam);
                UpdateCamCount();
            }
        }

        private void UpdateCamCount()
        {
            CamCountRun.Text     = $"({_cameras.Count}개)";
            TxtNoCams.Visibility = _cameras.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ════════════════════════════════════════════════════════════════
        //  TAB 4 — CELLID / PLC CONVERTER
        // ════════════════════════════════════════════════════════════════
        private void BtnAsciiToHex_Click(object s, RoutedEventArgs e)
        {
            string ascii = TxtCellAscii.Text;

            // 유효성 검사
            var (ok, msg) = CellIdConverter.ValidateCellId(ascii);
            TxtValidation.Text       = msg;
            TxtValidation.Foreground = ok
                ? new SolidColorBrush(WpfColor.FromRgb(0x3F, 0xB9, 0x50))
                : new SolidColorBrush(WpfColor.FromRgb(0xDA, 0x36, 0x33));

            if (!ok && string.IsNullOrWhiteSpace(ascii)) return;

            try
            {
                // HEX 바이트
                TxtHexResult.Text = CellIdConverter.AsciiToHex(ascii);

                // PLC 워드 테이블
                bool bigEnd = ChkBigEndian.IsChecked == true;
                var  words  = CellIdConverter.ToPlcWords(TxtHexResult.Text.Replace(" ", ""), bigEnd);
                var  sb     = new StringBuilder();
                foreach (var w in words)
                    sb.AppendLine(w.ToString());
                TxtPlcWords.Text = sb.ToString().TrimEnd();

                // Siemens DB
                if (int.TryParse(TxtDbNumber.Text, out int dbNum))
                    TxtSiemensDb.Text = CellIdConverter.ToSiemensDbString(
                        TxtHexResult.Text.Replace(" ", ""), dbNum);
            }
            catch (Exception ex) { Notify("변환 오류: " + ex.Message); }
        }

        private void BtnHexToAscii_Click(object s, RoutedEventArgs e)
        {
            try
            {
                TxtAsciiResult.Text = CellIdConverter.HexToAscii(TxtHexInput.Text);
            }
            catch (Exception ex)
            {
                TxtAsciiResult.Text = "";
                Notify("변환 오류: " + ex.Message);
            }
        }

        private void BtnCopyHex_Click(object s, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(TxtHexResult.Text))
                WpfClipboard.SetText(TxtHexResult.Text);
        }

        private void BtnCopyAscii_Click(object s, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(TxtAsciiResult.Text))
                WpfClipboard.SetText(TxtAsciiResult.Text);
        }

        // ════════════════════════════════════════════════════════════════
        //  TAB 5 — SCHEDULE / PROFILE
        // ════════════════════════════════════════════════════════════════
        private void ChkDelay_Changed(object s, RoutedEventArgs e)
            => DelayPanel.IsEnabled = ChkDelay.IsChecked == true;

        private void ChkAutoStop_Changed(object s, RoutedEventArgs e)
            => AutoStopPanel.IsEnabled = ChkAutoStop.IsChecked == true;

        private void BtnSaveProfile_Click(object s, RoutedEventArgs e)
        {
            string name = TxtProfileName.Text.Trim();
            if (string.IsNullOrEmpty(name)) { Notify("프로파일 이름을 입력하세요."); return; }

            try
            {
                ProfileManager.Save(name, BuildConfig());
                Notify($"✅ 프로파일 저장됨: {name}");
                RefreshProfiles();
            }
            catch (Exception ex) { Notify("저장 오류: " + ex.Message); }
        }

        private void BtnLoadProfile_Click(object s, RoutedEventArgs e)
        {
            if (LstProfiles.SelectedItem is not string name) { Notify("불러올 프로파일을 선택하세요."); return; }
            try
            {
                var cfg = ProfileManager.Load(name);
                if (cfg == null) { Notify("프로파일을 읽을 수 없습니다."); return; }
                ApplyConfig(cfg);
                Notify($"📥 프로파일 불러옴: {name}");
            }
            catch (Exception ex) { Notify("불러오기 오류: " + ex.Message); }
        }

        private void BtnDeleteProfile_Click(object s, RoutedEventArgs e)
        {
            if (LstProfiles.SelectedItem is not string name) { Notify("삭제할 프로파일을 선택하세요."); return; }
            if (WpfMsgBox.Show($"'{name}' 프로파일을 삭제할까요?", "삭제 확인",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            ProfileManager.Delete(name);
            RefreshProfiles();
        }

        private void BtnRefreshProfiles_Click(object s, RoutedEventArgs e) => RefreshProfiles();

        private void BtnOpenProfileDir_Click(object s, RoutedEventArgs e)
        {
            string dir = ProfileManager.ProfileDirectory;
            if (Directory.Exists(dir))
                Process.Start("explorer.exe", dir);
        }

        private void RefreshProfiles()
        {
            LstProfiles.ItemsSource = ProfileManager.ListProfiles();
        }

        // ════════════════════════════════════════════════════════════════
        //  START / PAUSE / STOP
        // ════════════════════════════════════════════════════════════════
        private async void BtnStart_Click(object s, RoutedEventArgs e)
        {
            if (!Validate(out string msg)) { Notify(msg); return; }
            _speedHistory.Clear();
            ClearChartLines();
            await _engine.StartAsync(BuildConfig());
        }

        private void BtnPause_Click(object s, RoutedEventArgs e)
        {
            if (_engine.State == SimulatorState.Running)  _engine.Pause();
            else if (_engine.State == SimulatorState.Paused) _engine.Resume();
        }

        private async void BtnStop_Click(object s, RoutedEventArgs e)
            => await _engine.StopAsync();

        // ════════════════════════════════════════════════════════════════
        //  LOG
        // ════════════════════════════════════════════════════════════════
        private void OnLog(LogEntry entry)
        {
            Dispatcher.Invoke(() =>
            {
                _allLogs.Add(entry);
                LogBadge.Text = _allLogs.Count.ToString();
                ApplyLogFilter();
            });
        }

        private void CmbFilter_Changed(object s, SelectionChangedEventArgs e)
        {
            if (LogList == null) return;
            ApplyLogFilter();
        }

        private void ApplyLogFilter()
        {
            if (LogList == null || CmbFilter == null) return;
            int filter = CmbFilter.SelectedIndex;
            var filtered = filter switch
            {
                1 => _allLogs.Where(l => l.Level == LogLevel.Success),
                2 => _allLogs.Where(l => l.Level == LogLevel.Warning),
                3 => _allLogs.Where(l => l.Level == LogLevel.Error),
                _ => _allLogs.AsEnumerable()
            };

            LogList.Items.Clear();
            foreach (var entry in filtered)
                LogList.Items.Add(MakeLogItem(entry));

            if (ChkAutoScroll.IsChecked == true && LogList.Items.Count > 0)
                LogList.ScrollIntoView(LogList.Items[^1]);
        }

        private TextBlock MakeLogItem(LogEntry entry)
        {
            WpfColor col = entry.Level switch
            {
                LogLevel.Success => WpfColor.FromRgb(0x3F, 0xB9, 0x50),
                LogLevel.Warning => WpfColor.FromRgb(0xD2, 0x99, 0x22),
                LogLevel.Error   => WpfColor.FromRgb(0xDA, 0x36, 0x33),
                _                => WpfColor.FromRgb(0x52, 0x5B, 0x67)
            };
            return new TextBlock
            {
                Text            = entry.ToString(),
                Foreground      = new SolidColorBrush(col),
                FontSize        = 11.5,
                FontFamily      = new WpfFontFamily("Consolas"),
                TextWrapping    = TextWrapping.Wrap
            };
        }

        private void BtnClearLog_Click(object s, RoutedEventArgs e)
        {
            _allLogs.Clear();
            LogList.Items.Clear();
            LogBadge.Text = "0";
        }

        private void BtnExportLog_Click(object s, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title      = "로그 내보내기",
                Filter     = "텍스트 파일|*.txt|CSV|*.csv",
                FileName   = $"simulator_log_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                File.WriteAllLines(dlg.FileName, _allLogs.Select(l => l.ToString()));
                Notify($"✅ 로그 저장됨: {dlg.FileName}");
            }
            catch (Exception ex) { Notify("저장 오류: " + ex.Message); }
        }

        // ════════════════════════════════════════════════════════════════
        //  STATS UPDATE (from engine thread → Dispatcher)
        // ════════════════════════════════════════════════════════════════
        private void OnStats(SimulatorStats st)
        {
            Dispatcher.Invoke(() =>
            {
                // Cards
                St0.Text      = $"{st.TotalGenerated:N0}";
                St1.Text      = $"{st.CurrentSpeed:F1}";
                St1Peak.Text  = $"최고: {st.PeakSpeed:F1}";
                St2.Text      = st.ElapsedTime.ToString(@"hh\:mm\:ss");
                St3.Text      = FormatBytes(st.OutputDirSizeBytes);
                St3Disk.Text  = st.FreeDiskBytes > 0 ? $"남은: {FormatBytes(st.FreeDiskBytes)}" : "디스크: —";

                // Progress bar
                int max = GetMaxFiles();
                if (max > 0)
                {
                    PrgPanel.Visibility = Visibility.Visible;
                    PrgBar.Maximum = max;
                    PrgBar.Value   = st.TotalGenerated;
                    TxtProg.Text   = $"{st.TotalGenerated:N0} / {max:N0}";
                }
                else PrgPanel.Visibility = Visibility.Collapsed;

                // Status bar
                StatusInfo.Text =
                    $"인덱스: {st.CurrentIndex:N0}   " +
                    $"평균: {st.AverageSpeed:F1} f/s   " +
                    $"오류: {st.ErrorCount}   " +
                    $"건너뜀: {st.SkippedCount}   " +
                    $"카메라: {st.ActiveCameras}";

                // Speed chart
                _speedHistory.Add(st.CurrentSpeed);
                if (_speedHistory.Count > SpeedHistoryMax)
                    _speedHistory.RemoveAt(0);
                DrawSpeedChart();

                // Camera label
                ChartCamLbl.Text = st.ActiveCameras > 0 ? $"카메라 {st.ActiveCameras}채널" : "";
            });
        }

        private void OnState(SimulatorState state)
        {
            Dispatcher.Invoke(() =>
            {
                ApplyState(state);
            });
        }

        private void ApplyState(SimulatorState state)
        {
            bool running = state == SimulatorState.Running;
            bool paused  = state == SimulatorState.Paused;
            bool stopped = state == SimulatorState.Stopped;

            BtnStart.IsEnabled = stopped;
            BtnPause.IsEnabled = running || paused;
            BtnStop.IsEnabled  = running || paused;

            BtnPause.Content = paused ? "▶  재개" : "⏸  정지";

            WpfColor dotColor = state switch
            {
                SimulatorState.Running => WpfColor.FromRgb(0x2E, 0xA0, 0x43),
                SimulatorState.Paused  => WpfColor.FromRgb(0xD2, 0x99, 0x22),
                _                      => WpfColor.FromRgb(0xDA, 0x36, 0x33)
            };
            StateDot.Fill = new SolidColorBrush(dotColor);
            StateName.Text = state switch
            {
                SimulatorState.Running => "실행 중",
                SimulatorState.Paused  => "일시정지",
                _                      => "중지됨"
            };
        }

        // ════════════════════════════════════════════════════════════════
        //  SPEED CHART (Canvas)
        // ════════════════════════════════════════════════════════════════
        private void DrawSpeedChart()
        {
            ClearChartLines();
            if (_speedHistory.Count < 2) return;

            double w = SpeedChart.ActualWidth;
            double h = SpeedChart.ActualHeight;
            if (w <= 0 || h <= 0) return;

            double maxVal = Math.Max(_speedHistory.Max(), 0.1);
            ChartMaxLbl.Text = $"{maxVal:F1}";

            // Grid lines
            for (int g = 1; g <= 4; g++)
            {
                double y = h - h * g / 4.0;
                var gl = new Line
                {
                    X1 = 0, X2 = w, Y1 = y, Y2 = y,
                    Stroke = new SolidColorBrush(WpfColor.FromArgb(0x20, 0x58, 0xA6, 0xFF)),
                    StrokeThickness = 1
                };
                SpeedChart.Children.Add(gl);
            }

            // Gradient fill
            var poly = new Polygon();
            poly.Points.Add(new System.Windows.Point(0, h));
            for (int i = 0; i < _speedHistory.Count; i++)
            {
                double x = w * i / (SpeedHistoryMax - 1);
                double y = h - h * (_speedHistory[i] / maxVal);
                poly.Points.Add(new System.Windows.Point(x, y));
            }
            poly.Points.Add(new System.Windows.Point(w * (_speedHistory.Count - 1) / (SpeedHistoryMax - 1), h));
            poly.Fill = new LinearGradientBrush(
                WpfColor.FromArgb(0x40, 0x23, 0x8B, 0xE6),
                WpfColor.FromArgb(0x05, 0x23, 0x8B, 0xE6),
                new System.Windows.Point(0, 0), new System.Windows.Point(0, 1));
            poly.StrokeThickness = 0;
            SpeedChart.Children.Add(poly);

            // Line
            for (int i = 1; i < _speedHistory.Count; i++)
            {
                double x1 = w * (i - 1) / (SpeedHistoryMax - 1);
                double y1 = h - h * (_speedHistory[i - 1] / maxVal);
                double x2 = w * i / (SpeedHistoryMax - 1);
                double y2 = h - h * (_speedHistory[i] / maxVal);
                var ln = new Line
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Stroke = new SolidColorBrush(WpfColor.FromRgb(0x23, 0x8B, 0xE6)),
                    StrokeThickness = 1.8,
                    StrokeLineJoin = PenLineJoin.Round
                };
                SpeedChart.Children.Add(ln);
            }

            // Dot at latest
            double lx = w * (_speedHistory.Count - 1) / (SpeedHistoryMax - 1);
            double ly = h - h * (_speedHistory[^1] / maxVal);
            var dot = new Ellipse { Width = 7, Height = 7, Fill = WpfBrushes.White };
            Canvas.SetLeft(dot, lx - 3.5);
            Canvas.SetTop(dot,  ly - 3.5);
            SpeedChart.Children.Add(dot);
        }

        private void ClearChartLines() => SpeedChart.Children.Clear();

        // ════════════════════════════════════════════════════════════════
        //  CONFIG BUILD / APPLY
        // ════════════════════════════════════════════════════════════════
        private SimulatorConfig BuildConfig()
        {
            int pad = int.TryParse(
                (CmbPad.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int p) ? p : 7;

            return new SimulatorConfig
            {
                SourceFile       = TxtSourceFile.Text,
                OutputDirectory  = TxtOutputDir.Text,
                FilePrefix       = TxtPrefix.Text,
                Extension        = (CmbExt.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "jpg",
                BatchSize        = (int)SldrBatch.Value,
                IntervalMs       = (int)SldrInterval.Value,
                StartingIndex    = int.TryParse(TxtStartIdx.Text, out int si) ? si : 1,
                Overwrite        = ChkOverwrite.IsChecked == true,
                MaxFiles         = int.TryParse(TxtMaxFiles.Text, out int mf) ? mf : 0,
                DigitPadding     = pad,
                AdditionalCameras = _cameras.ToList(),
                ErrorSkipRate    = SldrError.Value,
                AutoCleanup      = ChkCleanup.IsChecked == true,
                AutoCleanupKeep  = int.TryParse(TxtCleanupKeep.Text, out int ck) ? ck : 500,
                ScheduleDelaySec = ChkDelay.IsChecked == true
                    ? (int.TryParse(TxtDelaySec.Text, out int ds) ? ds : 0) : 0,
                AutoStopMinutes  = ChkAutoStop.IsChecked == true
                    ? (int.TryParse(TxtAutoStopMin.Text, out int as_) ? as_ : 0) : 0,
                DiskWarnMB       = long.TryParse(TxtDiskWarn.Text, out long dw) ? dw : 500
            };
        }

        private void ApplyConfig(SimulatorConfig cfg)
        {
            TxtSourceFile.Text = cfg.SourceFile;
            TxtOutputDir.Text  = cfg.OutputDirectory;
            TxtPrefix.Text     = cfg.FilePrefix;
            TxtStartIdx.Text   = cfg.StartingIndex.ToString();
            TxtMaxFiles.Text   = cfg.MaxFiles.ToString();
            ChkOverwrite.IsChecked = cfg.Overwrite;

            // Extension
            foreach (ComboBoxItem item in CmbExt.Items)
                if (item.Content?.ToString() == cfg.Extension)
                { CmbExt.SelectedItem = item; break; }

            // Padding
            foreach (ComboBoxItem item in CmbPad.Items)
                if (item.Tag?.ToString() == cfg.DigitPadding.ToString())
                { CmbPad.SelectedItem = item; break; }

            SldrBatch.Value    = cfg.BatchSize;
            SldrInterval.Value = cfg.IntervalMs;
            SldrError.Value    = cfg.ErrorSkipRate;

            ChkCleanup.IsChecked     = cfg.AutoCleanup;
            TxtCleanupKeep.Text      = cfg.AutoCleanupKeep.ToString();
            TxtDiskWarn.Text         = cfg.DiskWarnMB.ToString();

            ChkDelay.IsChecked       = cfg.ScheduleDelaySec > 0;
            TxtDelaySec.Text         = cfg.ScheduleDelaySec.ToString();
            ChkAutoStop.IsChecked    = cfg.AutoStopMinutes > 0;
            TxtAutoStopMin.Text      = cfg.AutoStopMinutes.ToString();

            // Cameras
            _cameras.Clear();
            foreach (var cam in cfg.AdditionalCameras) _cameras.Add(cam);
            UpdateCamCount();
        }

        // ════════════════════════════════════════════════════════════════
        //  VALIDATION
        // ════════════════════════════════════════════════════════════════
        private bool Validate(out string msg)
        {
            if (string.IsNullOrWhiteSpace(TxtSourceFile.Text) || !File.Exists(TxtSourceFile.Text))
            { msg = "소스 파일을 선택하세요."; return false; }
            if (string.IsNullOrWhiteSpace(TxtOutputDir.Text))
            { msg = "출력 경로를 선택하세요."; return false; }
            msg = "";
            return true;
        }

        // ════════════════════════════════════════════════════════════════
        //  HELPERS
        // ════════════════════════════════════════════════════════════════
        private int GetMaxFiles()
        {
            int.TryParse(TxtMaxFiles?.Text, out int v);
            return v;
        }

        private static string FormatInterval(int ms) => ms switch
        {
            < 1000   => $"{ms}ms",
            < 60000  => $"{ms / 1000.0:F1}초",
            _        => $"{ms / 60000.0:F1}분"
        };

        private static string FormatBytes(long b) => b switch
        {
            < 1024                  => $"{b} B",
            < 1024 * 1024           => $"{b / 1024.0:F1} KB",
            < 1024L * 1024 * 1024   => $"{b / 1024.0 / 1024:F1} MB",
            _                       => $"{b / 1024.0 / 1024 / 1024:F2} GB"
        };

        // ════════════════════════════════════════════════════════════════
        //  TAB 6 — CSV REPLAY
        // ════════════════════════════════════════════════════════════════
        private readonly CsvReplayEngine _csvEngine = new();

        private void BtnBrowseCsv_Click(object s, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title  = "CSV 파일 선택",
                Filter = "CSV 파일|*.csv|텍스트 파일|*.txt|모든 파일|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            TxtCsvFile.Text = dlg.FileName;
        }

        private void BtnLoadCsv_Click(object s, RoutedEventArgs e)
        {
            string path = TxtCsvFile.Text;
            if (!File.Exists(path)) { Notify("CSV 파일을 먼저 선택하세요."); return; }

            char delim = (CmbCsvDelim.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
            {
                ";"    => ';',
                "\t"   => '\t',
                "|"    => '|',
                _      => ','
            };

            var (ok, msg, rowCount) = _csvEngine.LoadCsv(path, delim);
            TxtCsvInfo.Text = msg;

            if (!ok) { Notify(msg); CsvPreviewPanel.Visibility = Visibility.Collapsed; return; }

            // 컬럼 콤보 채우기
            void FillCombo(WpfComboBox cmb)
            {
                cmb.Items.Clear();
                cmb.Items.Add(new WpfComboItem { Content = "— 사용 안 함 —", Tag = "" });
                foreach (var col in _csvEngine.Columns)
                    cmb.Items.Add(new WpfComboItem { Content = col, Tag = col });
                cmb.SelectedIndex = 0;
            }
            FillCombo(CmbCsvFileNameCol);
            FillCombo(CmbCsvCellIdCol);
            FillCombo(CmbCsvCountCol);

            // 미리보기
            var previewLines = new System.Text.StringBuilder();
            previewLines.AppendLine(string.Join(" | ", _csvEngine.Columns));
            previewLines.AppendLine(new string('─', 60));
            foreach (var row in _csvEngine.Rows.Take(3))
                previewLines.AppendLine(string.Join(" | ", _csvEngine.Columns.Select(c => row.Get(c))));
            TxtCsvPreview.Text = previewLines.ToString();
            CsvPreviewPanel.Visibility = Visibility.Visible;

            // 소스 이미지 자동 연동
            if (!string.IsNullOrEmpty(TxtSourceFile.Text))
                OnLog(new LogEntry { Message = $"📊 CSV 로드 완료: {rowCount:N0}행  |  컬럼: {_csvEngine.Columns.Count}개", Level = LogLevel.Success });
        }

        private void BtnBrowseCsvOutput_Click(object s, RoutedEventArgs e)
        {
            using var dlg = new WF.FolderBrowserDialog { Description = "CSV 출력 폴더 선택" };
            if (dlg.ShowDialog() == WF.DialogResult.OK)
                TxtCsvOutputDir.Text = dlg.SelectedPath;
        }

        private void BtnOpenCsvOutput_Click(object s, RoutedEventArgs e)
        {
            string p = TxtCsvOutputDir.Text;
            if (Directory.Exists(p)) Process.Start("explorer.exe", p);
            else Notify("폴더가 존재하지 않습니다.");
        }

        private async void BtnCsvStart_Click(object s, RoutedEventArgs e)
        {
            if (_csvEngine.Rows.Count == 0) { Notify("CSV를 먼저 로드하세요."); return; }
            if (!File.Exists(TxtSourceFile.Text))  { Notify("소스 이미지(TAB1)를 먼저 선택하세요."); return; }
            if (string.IsNullOrEmpty(TxtCsvOutputDir.Text) || TxtCsvOutputDir.Text.StartsWith("폴더"))
            { Notify("출력 폴더를 선택하세요."); return; }

            _csvEngine.LogEmitted   -= OnLog;
            _csvEngine.StatsUpdated -= OnCsvStats;
            _csvEngine.StateChanged -= OnCsvState;
            _csvEngine.LogEmitted   += OnLog;
            _csvEngine.StatsUpdated += OnCsvStats;
            _csvEngine.StateChanged += OnCsvState;

            string GetColTag(WpfComboBox cmb)
                => (cmb.SelectedItem as WpfComboItem)?.Tag?.ToString() ?? "";

            var cfg = new CsvReplayConfig
            {
                SourceFile      = TxtSourceFile.Text,
                CsvFile         = TxtCsvFile.Text,
                OutputDirectory = TxtCsvOutputDir.Text,
                Extension       = (CmbCsvExt.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "jpg",
                FileNameColumn  = GetColTag(CmbCsvFileNameCol),
                CellIdColumn    = GetColTag(CmbCsvCellIdCol),
                CountColumn     = GetColTag(CmbCsvCountCol),
                IntervalMs      = int.TryParse(TxtCsvInterval.Text, out int iv) ? iv : 500,
                Loop            = ChkCsvLoop.IsChecked == true,
                Overwrite       = ChkCsvOverwrite.IsChecked == true,
                UseRowIndexAsSeq = ChkCsvUseRowSeq.IsChecked == true,
                DigitPadding    = 7
            };

            CsvStatusPanel.Visibility = Visibility.Visible;
            await _csvEngine.StartAsync(cfg);
        }

        private void BtnCsvPause_Click(object s, RoutedEventArgs e)
        {
            if (_csvEngine.State == SimulatorState.Running)  _csvEngine.Pause();
            else if (_csvEngine.State == SimulatorState.Paused) _csvEngine.Resume();
        }

        private async void BtnCsvStop_Click(object s, RoutedEventArgs e)
            => await _csvEngine.StopAsync();

        private void OnCsvStats(CsvReplayStats st)
        {
            Dispatcher.Invoke(() =>
            {
                int total = st.TotalRows > 0 ? st.TotalRows : 1;
                PrgCsv.Value = st.ProgressPct;
                TxtCsvProgress.Text = $"{st.ProcessedCount:N0} / {st.TotalRows:N0}행" +
                    (st.LoopCount > 1 ? $"  (루프 {st.LoopCount}회)" : "");
                TxtCsvLastId.Text = string.IsNullOrEmpty(st.LastCellId)
                    ? st.LastFileName
                    : $"CELLID: {st.LastCellId}  →  {st.LastFileName}";
            });
        }

        private void OnCsvState(SimulatorState state)
        {
            Dispatcher.Invoke(() =>
            {
                BtnCsvStart.IsEnabled = state == SimulatorState.Stopped;
                BtnCsvPause.IsEnabled = state == SimulatorState.Running || state == SimulatorState.Paused;
                BtnCsvStop.IsEnabled  = state == SimulatorState.Running || state == SimulatorState.Paused;
                BtnCsvPause.Content   = state == SimulatorState.Paused ? "▶  재개" : "⏸  정지";
            });
        }

        // ════════════════════════════════════════════════════════════════
        //  TAB 7 — MERGE
        // ════════════════════════════════════════════════════════════════
        private readonly MergeEngine _mergeEngine = new();

        private void BtnMrgSrc_Click(object s, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title  = "소스 이미지 선택",
                Filter = "이미지 파일|*.jpg;*.jpeg;*.png;*.bmp;*.tiff;*.webp|모든 파일|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            TxtMrgSrc.Text = dlg.FileName;
            var fi = new FileInfo(dlg.FileName);
            TxtMrgSrcInfo.Text = $"{fi.Name}  |  {fi.Length / 1024.0:F1} KB  |  {fi.Extension.ToUpper()}";
        }

        private void BtnMrgLoadCsv_Click(object s, RoutedEventArgs e)
        {
            // 파일 선택 다이얼로그 (경로가 비어 있을 때)
            if (string.IsNullOrEmpty(TxtMrgCsv.Text) || TxtMrgCsv.Text.StartsWith("CSV"))
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title  = "CSV 파일 선택",
                    Filter = "CSV 파일|*.csv|텍스트 파일|*.txt|모든 파일|*.*"
                };
                if (dlg.ShowDialog() != true) return;
                TxtMrgCsv.Text = dlg.FileName;
            }

            char delim = (CmbMrgDelim.SelectedItem as WpfComboItem)?.Tag?.ToString() switch
            {
                ";" => ';', "\t" => '\t', "|" => '|', _ => ','
            };

            var (ok, msg, _) = _mergeEngine.LoadCsv(TxtMrgCsv.Text, delim);
            TxtMrgCsvInfo.Text = msg;

            if (!ok) { Notify(msg); return; }

            // 컬럼 콤보 채우기
            void Fill(WpfComboBox cmb, bool required)
            {
                cmb.Items.Clear();
                if (!required) cmb.Items.Add(new WpfComboItem { Content = "— 사용 안 함 —", Tag = "" });
                foreach (var col in _mergeEngine.Columns)
                    cmb.Items.Add(new WpfComboItem { Content = col, Tag = col });
                cmb.SelectedIndex = 0;
            }
            Fill(CmbMrgCellId,    required: true);
            Fill(CmbMrgSeq,       required: false);
            Fill(CmbMrgSubFolder, required: false);

            TxtMrgColumns.Text = string.Join("  |  ", _mergeEngine.Columns);
            MrgCsvStatus.Visibility = Visibility.Visible;

            OnLog(new LogEntry { Message = $"📊 MERGE CSV 로드: {_mergeEngine.Rows.Count:N0}행  |  컬럼: {string.Join(", ", _mergeEngine.Columns)}", Level = LogLevel.Success });
        }

        private void BtnMrgOut_Click(object s, RoutedEventArgs e)
        {
            using var dlg = new WF.FolderBrowserDialog { Description = "머지 출력 폴더 선택" };
            if (dlg.ShowDialog() == WF.DialogResult.OK)
                TxtMrgOut.Text = dlg.SelectedPath;
        }

        private void BtnMrgOpenOut_Click(object s, RoutedEventArgs e)
        {
            if (Directory.Exists(TxtMrgOut.Text)) Process.Start("explorer.exe", TxtMrgOut.Text);
            else Notify("폴더가 존재하지 않습니다.");
        }

        private async void BtnMrgStart_Click(object s, RoutedEventArgs e)
        {
            if (_mergeEngine.Rows.Count == 0)           { Notify("CSV를 먼저 로드하세요."); return; }
            if (!File.Exists(TxtMrgSrc.Text))            { Notify("소스 이미지를 선택하세요."); return; }
            if (string.IsNullOrEmpty(TxtMrgOut.Text) || TxtMrgOut.Text.StartsWith("폴더"))
                                                          { Notify("출력 폴더를 선택하세요."); return; }
            if ((CmbMrgCellId.SelectedItem as WpfComboItem)?.Tag?.ToString() is not string cellCol
                || string.IsNullOrEmpty(cellCol))         { Notify("CellID 컬럼을 선택하세요."); return; }

            _mergeEngine.LogEmitted   -= OnLog;
            _mergeEngine.StatsUpdated -= OnMergeStats;
            _mergeEngine.StateChanged -= OnMergeState;
            _mergeEngine.LogEmitted   += OnLog;
            _mergeEngine.StatsUpdated += OnMergeStats;
            _mergeEngine.StateChanged += OnMergeState;

            string GetTag(WpfComboBox cmb) => (cmb.SelectedItem as WpfComboItem)?.Tag?.ToString() ?? "";

            var cfg = new MergeConfig
            {
                SourceImageFile  = TxtMrgSrc.Text,
                CsvFile          = TxtMrgCsv.Text,
                OutputDirectory  = TxtMrgOut.Text,
                Extension        = (CmbMrgExt.SelectedItem as WpfComboItem)?.Content?.ToString() ?? "jpg",
                CellIdColumn     = GetTag(CmbMrgCellId),
                SeqColumn        = GetTag(CmbMrgSeq),
                SubFolderColumn  = GetTag(CmbMrgSubFolder),
                AddSeqSuffix     = ChkMrgSeqSuffix.IsChecked == true,
                AddTimestamp     = ChkMrgTimestamp.IsChecked == true,
                CreateSubFolders = ChkMrgSubFolders.IsChecked == true,
                Loop             = ChkMrgLoop.IsChecked == true,
                Overwrite        = ChkMrgOverwrite.IsChecked == true,
                IntervalMs       = int.TryParse(TxtMrgInterval.Text, out int iv) ? iv : 1000,
                DigitPadding     = 7
            };

            MrgStatusPanel.Visibility = Visibility.Visible;
            await _mergeEngine.StartAsync(cfg);
        }

        private void BtnMrgPause_Click(object s, RoutedEventArgs e)
        {
            if (_mergeEngine.State == SimulatorState.Running) _mergeEngine.Pause();
            else if (_mergeEngine.State == SimulatorState.Paused) _mergeEngine.Resume();
        }

        private async void BtnMrgStop_Click(object s, RoutedEventArgs e)
            => await _mergeEngine.StopAsync();

        private void OnMergeStats(MergeStats st)
        {
            Dispatcher.Invoke(() =>
            {
                PrgMrg.Value       = st.ProgressPct;
                TxtMrgProg.Text    = $"{st.OutputCount:N0} / {st.TotalRows:N0}행" +
                    (st.LoopCount > 1 ? $"  루프 {st.LoopCount}회" : "") +
                    $"  |  {st.SpeedFps:F1} f/s";
                TxtMrgCellNow.Text = string.IsNullOrEmpty(st.CurrentCellId)
                    ? "" : $"▶  CellID: {st.CurrentCellId}";
                TxtMrgLastPath.Text = st.LastOutputPath;
            });
        }

        private void OnMergeState(SimulatorState state)
        {
            Dispatcher.Invoke(() =>
            {
                BtnMrgStart.IsEnabled = state == SimulatorState.Stopped;
                BtnMrgPause.IsEnabled = state != SimulatorState.Stopped;
                BtnMrgStop.IsEnabled  = state != SimulatorState.Stopped;
                BtnMrgPause.Content   = state == SimulatorState.Paused ? "▶  재개" : "⏸  정지";
            });
        }

        // ────────────────────────────────────────────────────────────────
        //  MERGE 모드 전환
        // ────────────────────────────────────────────────────────────────
        private bool _isMergeTestMode = false;

        private void ModeBorder_Click(object s, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (s is not Border clicked) return;
            _isMergeTestMode = clicked.Name == "ModeTestBorder";

            // 선택된 border 하이라이트
            ModeRealBorder.BorderBrush = _isMergeTestMode
                ? new SolidColorBrush(WpfColor.FromRgb(0x30, 0x36, 0x3D))
                : new SolidColorBrush(WpfColor.FromRgb(0x23, 0x8B, 0xE6));
            ModeRealBorder.Background  = _isMergeTestMode
                ? new SolidColorBrush(WpfColor.FromRgb(0x21, 0x26, 0x2D))
                : new SolidColorBrush(WpfColor.FromRgb(0x1C, 0x28, 0x43));
            ModeTestBorder.BorderBrush = _isMergeTestMode
                ? new SolidColorBrush(WpfColor.FromRgb(0x23, 0x8B, 0xE6))
                : new SolidColorBrush(WpfColor.FromRgb(0x30, 0x36, 0x3D));
            ModeTestBorder.Background  = _isMergeTestMode
                ? new SolidColorBrush(WpfColor.FromRgb(0x0D, 0x20, 0x37))
                : new SolidColorBrush(WpfColor.FromRgb(0x21, 0x26, 0x2D));

            PanelCsvMode.Visibility  = _isMergeTestMode ? Visibility.Collapsed : Visibility.Visible;
            PanelTestMode.Visibility = _isMergeTestMode ? Visibility.Visible   : Visibility.Collapsed;
            MrgStatusPanel.Visibility = Visibility.Collapsed;
            TestStatusPanel.Visibility = Visibility.Collapsed;
        }

        // ────────────────────────────────────────────────────────────────
        //  테스트 모드 핸들러
        // ────────────────────────────────────────────────────────────────
        private void BtnTestSrc_Click(object s, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title  = "소스 이미지 선택",
                Filter = "이미지 파일|*.jpg;*.jpeg;*.png;*.bmp;*.tiff;*.webp|모든 파일|*.*"
            };
            if (dlg.ShowDialog() == true) TxtTestSrc.Text = dlg.FileName;
        }

        private void BtnTestOut_Click(object s, RoutedEventArgs e)
        {
            using var dlg = new WF.FolderBrowserDialog { Description = "테스트 출력 폴더 선택" };
            if (dlg.ShowDialog() == WF.DialogResult.OK) TxtTestOut.Text = dlg.SelectedPath;
        }

        private void BtnTestOpenOut_Click(object s, RoutedEventArgs e)
        {
            if (Directory.Exists(TxtTestOut.Text)) Process.Start("explorer.exe", TxtTestOut.Text);
            else Notify("폴더가 존재하지 않습니다.");
        }

        private void BtnTestPreview_Click(object s, RoutedEventArgs e)
            => TxtTestPreview.Text = BuildTestCellId(1) + "  ~  " + BuildTestCellId(
                int.TryParse(TxtTestCount.Text, out int c) ? c : 1);

        private string BuildTestCellId(int num)
        {
            string prefix = TxtTestPrefix.Text.Trim();
            int pad = int.TryParse(
                (CmbTestPad.SelectedItem as WpfComboItem)?.Tag?.ToString(), out int p) ? p : 7;
            string ext = (CmbTestExt.SelectedItem as WpfComboItem)?.Content?.ToString() ?? "jpg";
            return $"{prefix}{num.ToString($"D{pad}")}.{ext}";
        }

        // 테스트용 MergeEngine 재사용 (가상 CSV 생성 후 주입)
        private async void BtnTestStart_Click(object s, RoutedEventArgs e)
        {
            if (!File.Exists(TxtTestSrc.Text))   { Notify("소스 이미지를 선택하세요."); return; }
            if (string.IsNullOrEmpty(TxtTestOut.Text) || TxtTestOut.Text.StartsWith("폴더"))
                                                   { Notify("출력 폴더를 선택하세요."); return; }
            if (!int.TryParse(TxtTestCount.Text, out int count) || count < 1)
                                                   { Notify("생성 개수를 올바르게 입력하세요."); return; }

            // 가상 CSV 데이터를 MergeEngine에 직접 주입
            int pad    = int.TryParse((CmbTestPad.SelectedItem as WpfComboItem)?.Tag?.ToString(), out int p) ? p : 7;
            int startN = int.TryParse(TxtTestStart.Text, out int sn) ? sn : 1;
            string prefix  = TxtTestPrefix.Text.Trim();
            string colName = "CELLID";

            var testRows = Enumerable.Range(startN, count).Select(n => new CsvRow
            {
                RowIndex = n - startN,
                Fields   = new Dictionary<string, string> { { colName, $"{prefix}{n.ToString($"D{pad}")}" } }
            }).ToList();

            _mergeEngine.InjectTestData(new List<string> { colName }, testRows);

            _mergeEngine.LogEmitted   -= OnLog;
            _mergeEngine.StatsUpdated -= OnTestStats;
            _mergeEngine.StateChanged -= OnTestState;
            _mergeEngine.LogEmitted   += OnLog;
            _mergeEngine.StatsUpdated += OnTestStats;
            _mergeEngine.StateChanged += OnTestState;

            var cfg = new MergeConfig
            {
                SourceImageFile  = TxtTestSrc.Text,
                CsvFile          = "(테스트 모드 — CSV 없음)",
                OutputDirectory  = TxtTestOut.Text,
                Extension        = (CmbTestExt.SelectedItem as WpfComboItem)?.Content?.ToString() ?? "jpg",
                CellIdColumn     = colName,
                AddSeqSuffix     = false,
                AddTimestamp     = false,
                CreateSubFolders = false,
                Loop             = ChkTestLoop.IsChecked == true,
                Overwrite        = ChkTestOverwrite.IsChecked == true,
                IntervalMs       = int.TryParse(TxtTestInterval.Text, out int iv) ? iv : 500,
                DigitPadding     = pad
            };

            TestStatusPanel.Visibility = Visibility.Visible;
            await _mergeEngine.StartAsync(cfg);
        }

        private void BtnTestPause_Click(object s, RoutedEventArgs e)
        {
            if (_mergeEngine.State == SimulatorState.Running) _mergeEngine.Pause();
            else if (_mergeEngine.State == SimulatorState.Paused) _mergeEngine.Resume();
        }

        private async void BtnTestStop_Click(object s, RoutedEventArgs e)
            => await _mergeEngine.StopAsync();

        private void OnTestStats(MergeStats st)
        {
            Dispatcher.Invoke(() =>
            {
                PrgTest.Value       = st.ProgressPct;
                TxtTestProg.Text    = $"{st.OutputCount:N0} / {st.TotalRows:N0}  |  {st.SpeedFps:F1} f/s";
                TxtTestCellNow.Text = string.IsNullOrEmpty(st.CurrentCellId) ? "" : $"▶  {st.CurrentCellId}";
            });
        }

        private void OnTestState(SimulatorState state)
        {
            Dispatcher.Invoke(() =>
            {
                BtnTestStart.IsEnabled = state == SimulatorState.Stopped;
                BtnTestPause.IsEnabled = state != SimulatorState.Stopped;
                BtnTestStop.IsEnabled  = state != SimulatorState.Stopped;
                BtnTestPause.Content   = state == SimulatorState.Paused ? "▶  재개" : "⏸  정지";
            });
        }

        // ════════════════════════════════════════════════════════════════
        //  TAB 8 — PLC 시뮬레이터 (TCP 서버)
        // ════════════════════════════════════════════════════════════════
        private readonly PlcSimulator _plc = new();

        private void BtnPlcPreview_Click(object s, RoutedEventArgs e)
        {
            if (!long.TryParse(TxtPlcStart.Text, out long cnt)) cnt = 1000000000L;
            string countStr = cnt.ToString("D10");
            int id0 = int.Parse(countStr.Substring(0, 3));
            int id1 = int.Parse(countStr.Substring(3, 3));
            int id2 = int.Parse(countStr.Substring(6, 2));
            int id3 = int.Parse(countStr.Substring(8, 2));
            TxtPlcPreview.Text = $"{countStr}  →  ID_0:{id0}, ID_1:{id1}, ID_2:{id2}, ID_3:{id3}";
        }

        private void BtnPlcOut_Click(object s, RoutedEventArgs e)
        {
            using var dlg = new WF.FolderBrowserDialog { Description = "PLC CSV 출력 폴더 선택" };
            if (dlg.ShowDialog() == WF.DialogResult.OK) TxtPlcOut.Text = dlg.SelectedPath;
        }

        private void BtnPlcOpenOut_Click(object s, RoutedEventArgs e)
        {
            if (Directory.Exists(TxtPlcOut.Text)) Process.Start("explorer.exe", TxtPlcOut.Text);
            else Notify("폴더가 존재하지 않습니다.");
        }

        private async void BtnPlcStart_Click(object s, RoutedEventArgs e)
        {
            _plc.LogEmitted   -= OnLog;
            _plc.StatsUpdated -= OnPlcStats;
            _plc.StateChanged -= OnPlcState;
            _plc.LogEmitted   += OnLog;
            _plc.StatsUpdated += OnPlcStats;
            _plc.StateChanged += OnPlcState;

            var cfg = new PlcConfig
            {
                StartCount      = long.TryParse(TxtPlcStart.Text, out long sc) ? sc : 1000000000L,
                TotalCount      = int.TryParse(TxtPlcCount.Text, out int tc) ? tc : 0,
                TcpPort         = int.TryParse(TxtPlcPort.Text, out int port) ? port : 5000,
                IntervalMs      = int.TryParse(TxtPlcInterval.Text, out int iv) ? iv : 2000,
                WriteCsvLog     = ChkPlcWriteCsv.IsChecked == true,
                OutputDirectory = TxtPlcOut.Text.StartsWith("폴더") ? "" : TxtPlcOut.Text,
                Loop            = ChkPlcLoop.IsChecked == true,
            };

            PlcStatusPanel.Visibility = Visibility.Visible;
            await _plc.StartAsync(cfg);
        }

        private void BtnPlcPause_Click(object s, RoutedEventArgs e)
        {
            if (_plc.State == SimulatorState.Running) _plc.Pause();
            else if (_plc.State == SimulatorState.Paused) _plc.Resume();
        }

        private async void BtnPlcStop_Click(object s, RoutedEventArgs e)
            => await _plc.StopAsync();

        private void OnPlcStats(PlcStats st)
        {
            Dispatcher.Invoke(() =>
            {
                TxtPlcStatCount.Text   = $"송신: {st.OutputCount:N0}개  |  {st.SpeedFps:F1}/s";
                TxtPlcConnected.Text   = $"접속: {st.ConnectedClients}";
                TxtPlcStatLast.Text    = st.LastCsvLine;
            });
        }

        private void OnPlcState(SimulatorState state)
        {
            Dispatcher.Invoke(() =>
            {
                BtnPlcStart.IsEnabled = state == SimulatorState.Stopped;
                BtnPlcPause.IsEnabled = state != SimulatorState.Stopped;
                BtnPlcStop.IsEnabled  = state != SimulatorState.Stopped;
                BtnPlcPause.Content   = state == SimulatorState.Paused ? "▶  재개" : "⏸  정지";
            });
        }

        private void Notify(string msg)
            => WpfMsgBox.Show(msg, "Image Simulator AJH", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
