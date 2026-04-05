using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Formats.Webp;

namespace ImageSimulator
{
    public enum SimulatorState  { Stopped, Running, Paused }
    public enum LogLevel        { Info, Success, Warning, Error }

    public class LogEntry
    {
        public DateTime Timestamp { get; init; } = DateTime.Now;
        public string   Message   { get; init; } = "";
        public LogLevel Level     { get; init; }
        public override string ToString() => $"[{Timestamp:HH:mm:ss.fff}]  {Message}";
    }

    public class CameraProfile
    {
        public string Name            { get; set; } = "CAM";
        public string OutputDirectory { get; set; } = "";
        public string FilePrefix      { get; set; } = "";
        public bool   Enabled         { get; set; } = true;
        public override string ToString() => Name;
    }

    public class SimulatorConfig
    {
        public string SourceFile       { get; set; } = "";
        public string OutputDirectory  { get; set; } = "";
        public string FilePrefix       { get; set; } = "";
        public string Extension        { get; set; } = "jpg";
        public int    BatchSize        { get; set; } = 3;
        public int    IntervalMs       { get; set; } = 2000;
        public int    StartingIndex    { get; set; } = 1;
        public bool   Overwrite        { get; set; } = true;
        public int    MaxFiles         { get; set; } = 0;
        public int    DigitPadding     { get; set; } = 7;
        public List<CameraProfile> AdditionalCameras { get; set; } = new();
        public double ErrorSkipRate    { get; set; } = 0.0;
        public bool   AutoCleanup      { get; set; } = false;
        public int    AutoCleanupKeep  { get; set; } = 500;
        public int    ScheduleDelaySec { get; set; } = 0;
        public int    AutoStopMinutes  { get; set; } = 0;
        public long   DiskWarnMB       { get; set; } = 500;

        // ── YAML 스펙 파일명 모드 ──────────────────────────────────────
        // true  → {okng}_{yyMMdd}_{HHmmss}_{cellcount10}_{camno}_{partname}.{ext}
        //         예) 1_260325_101935_1234567890_1_PART_cam1.jpg
        // false → 기존 방식 ({prefix}{index}.{ext})
        public bool   YamlFilenameMode { get; set; } = false;
        public int    YamlOkNg         { get; set; } = 1;      // 1=OK, 0=NG
        public long   YamlCellStart    { get; set; } = 1000000000L; // 10자리 시작
        public int    YamlCamNo        { get; set; } = 1;
        public string YamlPartName     { get; set; } = "PART";
    }

    public class SimulatorStats
    {
        public DateTime StartTime          { get; set; }
        public int      CurrentIndex       { get; set; }
        public int      TotalGenerated     { get; set; }
        public int      SkippedCount       { get; set; }
        public int      ErrorCount         { get; set; }
        public int      InjectedErrors     { get; set; }
        public double   CurrentSpeed       { get; set; }
        public double   AverageSpeed       { get; set; }
        public double   PeakSpeed          { get; set; }
        public TimeSpan ElapsedTime        { get; set; }
        public long     OutputDirSizeBytes { get; set; }
        public long     FreeDiskBytes      { get; set; }
        public string   LastFileName       { get; set; } = "";
        public int      ActiveCameras      { get; set; }
    }

    public class SimulatorEngine
    {
        private CancellationTokenSource?      _cts;
        private Task?                         _workerTask;
        private readonly ManualResetEventSlim _pauseGate = new(true);
        private readonly Random               _rng       = new();

        public SimulatorState State { get; private set; } = SimulatorState.Stopped;
        public SimulatorStats Stats { get; private set; } = new();

        public event Action<LogEntry>?       LogEmitted;
        public event Action<SimulatorStats>? StatsUpdated;
        public event Action<SimulatorState>? StateChanged;

        public async Task StartAsync(SimulatorConfig config)
        {
            if (State != SimulatorState.Stopped) return;
            _cts = new CancellationTokenSource();
            _pauseGate.Set();
            Stats = new SimulatorStats { StartTime = DateTime.Now, CurrentIndex = config.StartingIndex };
            SetState(SimulatorState.Running);
            _workerTask = Task.Run(() => WorkerLoop(config, _cts.Token));
            await Task.CompletedTask;
        }

        public void Pause()
        {
            if (State != SimulatorState.Running) return;
            _pauseGate.Reset();
            SetState(SimulatorState.Paused);
            Emit("⏸ 일시정지됨", LogLevel.Warning);
        }

        public void Resume()
        {
            if (State != SimulatorState.Paused) return;
            _pauseGate.Set();
            SetState(SimulatorState.Running);
            Emit("▶ 재개됨", LogLevel.Success);
        }

        public async Task StopAsync()
        {
            if (State == SimulatorState.Stopped) return;
            _pauseGate.Set();
            _cts?.Cancel();
            if (_workerTask != null) await _workerTask.ConfigureAwait(false);
            SetState(SimulatorState.Stopped);
        }

        private void WorkerLoop(SimulatorConfig config, CancellationToken token)
        {
            try
            {
                // 지연 시작
                if (config.ScheduleDelaySec > 0)
                {
                    Emit($"⏰ {config.ScheduleDelaySec}초 후 자동 시작됩니다...", LogLevel.Warning);
                    SetState(SimulatorState.Paused);
                    for (int cd = config.ScheduleDelaySec; cd > 0; cd--)
                    {
                        if (token.IsCancellationRequested) return;
                        Emit($"  ⌛ {cd}초...", LogLevel.Info);
                        Thread.Sleep(1000);
                    }
                    SetState(SimulatorState.Running);
                }

                Directory.CreateDirectory(config.OutputDirectory);
                foreach (var cam in config.AdditionalCameras.Where(c => c.Enabled && !string.IsNullOrEmpty(c.OutputDirectory)))
                    Directory.CreateDirectory(cam.OutputDirectory);

                int activeCams = 1 + config.AdditionalCameras.Count(c => c.Enabled && !string.IsNullOrEmpty(c.OutputDirectory));
                Stats.ActiveCameras = activeCams;

                Emit($"🚀 시뮬레이터 시작  |  카메라 {activeCams}개  |  배치 {config.BatchSize}  |  {config.IntervalMs}ms", LogLevel.Info);
                Emit($"📂 소스: {config.SourceFile}", LogLevel.Info);
                Emit($"📁 주 출력: {config.OutputDirectory}", LogLevel.Info);
                if (config.ErrorSkipRate > 0)
                    Emit($"💉 에러 주입 {config.ErrorSkipRate:F1}% 활성화", LogLevel.Warning);
                if (config.AutoCleanup)
                    Emit($"🧹 자동 정리 활성화 (최근 {config.AutoCleanupKeep}개 유지)", LogLevel.Info);

                var totalSw = Stopwatch.StartNew();
                var speedSw = Stopwatch.StartNew();
                var diskSw  = Stopwatch.StartNew();
                int speedN  = 0;
                string fmt  = $"D{config.DigitPadding}";

                while (!token.IsCancellationRequested)
                {
                    if (!_pauseGate.Wait(100, token)) continue;
                    if (token.IsCancellationRequested) break;

                    // 시간 기반 자동 종료
                    if (config.AutoStopMinutes > 0 && totalSw.Elapsed.TotalMinutes >= config.AutoStopMinutes)
                    { Emit($"⏱ 자동 종료: {config.AutoStopMinutes}분 경과", LogLevel.Warning); break; }

                    // 디스크 감시
                    if (diskSw.Elapsed.TotalSeconds >= 10)
                    {
                        try
                        {
                            var drive = new DriveInfo(Path.GetPathRoot(config.OutputDirectory) ?? "C:\\");
                            Stats.FreeDiskBytes = drive.AvailableFreeSpace;
                            long freeMB = Stats.FreeDiskBytes / (1024 * 1024);
                            if (freeMB < config.DiskWarnMB)
                                Emit($"⚠ 디스크 부족! 남은 공간: {freeMB:N0} MB", LogLevel.Warning);
                        }
                        catch { }
                        diskSw.Restart();
                    }

                int batchDone = 0;
                long yamlCell = config.YamlCellStart + Stats.CurrentIndex - config.StartingIndex;

                for (int i = 0; i < config.BatchSize; i++)
                {
                        if (token.IsCancellationRequested) goto Done;

                        // 에러 주입
                        if (config.ErrorSkipRate > 0 && _rng.NextDouble() * 100.0 < config.ErrorSkipRate)
                        {
                            Emit($"💉 에러 주입 스킵: #{Stats.CurrentIndex.ToString(fmt)}", LogLevel.Warning);
                            Stats.CurrentIndex++;
                            Stats.InjectedErrors++;
                            yamlCell++;
                            continue;
                        }

                        // ── 파일명 결정 ──────────────────────────────
                        string fname;
                        if (config.YamlFilenameMode)
                        {
                            // {okng}_{yyMMdd}_{HHmmss}_{cellcount10}_{camno}_{partname}.{ext}
                            var now = DateTime.Now;
                            fname = $"{config.YamlOkNg}_{now:yyMMdd}_{now:HHmmss}" +
                                    $"_{yamlCell:D10}_{config.YamlCamNo}_{config.YamlPartName}" +
                                    $"_cam{config.YamlCamNo}.{config.Extension}";
                        }
                        else
                        {
                            fname = $"{config.FilePrefix}{Stats.CurrentIndex.ToString(fmt)}.{config.Extension}";
                        }

                        string dest = Path.Combine(config.OutputDirectory, fname);

                        if (!config.Overwrite && File.Exists(dest))
                        { Stats.CurrentIndex++; Stats.SkippedCount++; continue; }

                        try
                        {
                            ConvertImage(config.SourceFile, dest, config.Extension);

                            // 추가 카메라
                            foreach (var cam in config.AdditionalCameras
                                .Where(c => c.Enabled && !string.IsNullOrEmpty(c.OutputDirectory)))
                            {
                                string cf = $"{cam.FilePrefix}{Stats.CurrentIndex.ToString(fmt)}.{config.Extension}";
                                File.Copy(dest, Path.Combine(cam.OutputDirectory, cf), true);
                            }

                            Stats.CurrentIndex++;
                            Stats.TotalGenerated++;
                            Stats.LastFileName = fname;
                            batchDone++;
                            speedN++;
                            yamlCell++;
                        }
                        catch (Exception ex)
                        {
                            Stats.ErrorCount++;
                            Emit($"❌ 오류 [{fname}]: {ex.Message}", LogLevel.Error);
                        }

                        if (config.MaxFiles > 0 && Stats.TotalGenerated >= config.MaxFiles)
                        { Emit($"🏁 목표 달성! {config.MaxFiles:N0}개 생성 완료", LogLevel.Success); goto Done; }
                    }

                    // 속도
                    double sec = speedSw.Elapsed.TotalSeconds;
                    if (sec >= 1.0)
                    {
                        Stats.CurrentSpeed = speedN / sec;
                        Stats.PeakSpeed    = Math.Max(Stats.PeakSpeed, Stats.CurrentSpeed);
                        Stats.AverageSpeed = totalSw.Elapsed.TotalSeconds > 0
                            ? Stats.TotalGenerated / totalSw.Elapsed.TotalSeconds : 0;
                        speedN = 0;
                        speedSw.Restart();
                    }
                    Stats.ElapsedTime = totalSw.Elapsed;

                    try
                    {
                        Stats.OutputDirSizeBytes = new DirectoryInfo(config.OutputDirectory).GetFiles().Sum(f => f.Length);
                        var drv = new DriveInfo(Path.GetPathRoot(config.OutputDirectory) ?? "C:\\");
                        Stats.FreeDiskBytes = drv.AvailableFreeSpace;
                    }
                    catch { }

                    StatsUpdated?.Invoke(Stats);

                    if (batchDone > 0)
                        Emit($"✅ +{batchDone}  →  총 {Stats.TotalGenerated:N0}개  |  " +
                             $"{Stats.CurrentSpeed:F1} f/s  |  {Stats.LastFileName}", LogLevel.Success);

                    // 자동 정리
                    if (config.AutoCleanup && Stats.TotalGenerated % 50 == 0 && Stats.TotalGenerated > 0)
                        DoCleanup(config.OutputDirectory, config.Extension, config.AutoCleanupKeep);

                    // 인터벌
                    int rem = config.IntervalMs;
                    while (rem > 0 && !token.IsCancellationRequested)
                    { _pauseGate.Wait(token); Thread.Sleep(Math.Min(rem, 50)); rem -= 50; }
                }
                Done:;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Emit($"❌ 치명적 오류: {ex.Message}", LogLevel.Error); }
            finally
            {
                Stats.ElapsedTime = DateTime.Now - Stats.StartTime;
                StatsUpdated?.Invoke(Stats);
                Emit($"⏹ 종료  |  생성: {Stats.TotalGenerated:N0}  |  경과: {Stats.ElapsedTime:hh\\:mm\\:ss}  |  " +
                     $"오류: {Stats.ErrorCount}  |  주입: {Stats.InjectedErrors}  |  건너뜀: {Stats.SkippedCount}", LogLevel.Info);
                SetState(SimulatorState.Stopped);
            }
        }

        private static void DoCleanup(string dir, string ext, int keep)
        {
            try
            {
                var files = new DirectoryInfo(dir).GetFiles($"*.{ext}").OrderBy(f => f.Name).ToArray();
                for (int i = 0; i < files.Length - keep; i++)
                    try { files[i].Delete(); } catch { }
            }
            catch { }
        }

        private static void ConvertImage(string src, string dest, string ext)
        {
            string srcExt = Path.GetExtension(src).TrimStart('.').ToLower();
            string dstExt = ext.ToLower().Trim('.');
            if (srcExt == dstExt) { File.Copy(src, dest, true); return; }

            SixLabors.ImageSharp.Formats.IImageEncoder enc = dstExt switch
            {
                "jpg" or "jpeg" => new JpegEncoder { Quality = 90 },
                "png"           => new PngEncoder  { CompressionLevel = PngCompressionLevel.DefaultCompression },
                "bmp"           => new BmpEncoder  (),
                "tiff" or "tif" => new TiffEncoder (),
                "webp"          => new WebpEncoder { Quality = 85, Method = WebpEncodingMethod.Default },
                _               => new JpegEncoder { Quality = 90 }
            };

            using var inStream  = File.OpenRead(src);
            using var img       = SixLabors.ImageSharp.Image.Load(inStream);
            using var outStream = File.Create(dest);
            img.Save(outStream, enc);
        }

        private void Emit(string msg, LogLevel lvl)
            => LogEmitted?.Invoke(new LogEntry { Message = msg, Level = lvl });
        private void SetState(SimulatorState s) { State = s; StateChanged?.Invoke(s); }
    }
}
