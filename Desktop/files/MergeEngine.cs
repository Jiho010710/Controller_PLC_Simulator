using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ImageSimulator
{
    // ── 머지 설정 ─────────────────────────────────────────────────────────
    public class MergeConfig
    {
        // 소스
        public string SourceImageFile   { get; set; } = "";   // 복사할 원본 이미지
        public string CsvFile           { get; set; } = "";   // PLC/외부 CSV
        public char   Delimiter         { get; set; } = ',';

        // 컬럼 매핑
        public string CellIdColumn      { get; set; } = "";   // 파일명이 될 CellID 컬럼
        public string SubFolderColumn   { get; set; } = "";   // 행마다 다른 하위폴더 (선택)
        public string SeqColumn         { get; set; } = "";   // 시퀀스/순번 컬럼 (선택)

        // 출력
        public string OutputDirectory   { get; set; } = "";
        public string Extension         { get; set; } = "jpg";
        public bool   AddTimestamp      { get; set; } = false; // CellID_yyyyMMddHHmmss.jpg
        public bool   AddSeqSuffix      { get; set; } = false; // CellID_0000001.jpg
        public int    DigitPadding      { get; set; } = 7;
        public bool   CreateSubFolders  { get; set; } = false;
        public bool   Overwrite         { get; set; } = true;

        // 재생 제어
        public int    IntervalMs        { get; set; } = 1000;
        public bool   Loop              { get; set; } = false;
        public int    StartRow          { get; set; } = 0;
    }

    // ── 머지 통계 ─────────────────────────────────────────────────────────
    public class MergeStats
    {
        public int      TotalRows       { get; set; }
        public int      CurrentRowIdx   { get; set; }
        public int      OutputCount     { get; set; }
        public int      ErrorCount      { get; set; }
        public int      DupSkipped      { get; set; }
        public double   ProgressPct     { get; set; }
        public string   CurrentCellId   { get; set; } = "";
        public string   LastOutputPath  { get; set; } = "";
        public TimeSpan ElapsedTime     { get; set; }
        public int      LoopCount       { get; set; }
        public double   SpeedFps        { get; set; }
    }

    // ── 엔진 ─────────────────────────────────────────────────────────────
    public class MergeEngine
    {
        private CancellationTokenSource?      _cts;
        private Task?                         _workerTask;
        private readonly ManualResetEventSlim _pauseGate = new(true);

        public SimulatorState State  { get; private set; } = SimulatorState.Stopped;
        public MergeStats     Stats  { get; private set; } = new();
        public List<string>   Columns { get; private set; } = new();
        public List<CsvRow>   Rows    { get; private set; } = new();

        /// <summary>테스트 모드: CSV 없이 외부에서 행 데이터를 직접 주입</summary>
        public void InjectTestData(List<string> columns, List<CsvRow> rows)
        {
            Columns = columns;
            Rows    = rows;
        }

        public event Action<LogEntry>?       LogEmitted;
        public event Action<MergeStats>?     StatsUpdated;
        public event Action<SimulatorState>? StateChanged;

        // ── CSV 로드 ────────────────────────────────────────────────────
        public (bool ok, string msg, int rowCount) LoadCsv(string path, char delim = ',')
        {
            try
            {
                var lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Length < 2) return (false, "CSV에 데이터 행이 없습니다.", 0);

                string[] headers = SplitLine(lines[0], delim);
                Columns = headers.Select(h => h.Trim('"', ' ')).ToList();

                Rows = new List<CsvRow>();
                for (int i = 1; i < lines.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(lines[i])) continue;
                    string[] vals = SplitLine(lines[i], delim);
                    var fields = new Dictionary<string, string>();
                    for (int c = 0; c < Columns.Count; c++)
                        fields[Columns[c]] = c < vals.Length ? vals[c].Trim('"', ' ') : "";
                    Rows.Add(new CsvRow { RowIndex = i - 1, Fields = fields });
                }
                return (true, $"✅ {Rows.Count:N0}행, {Columns.Count}컬럼 로드 완료", Rows.Count);
            }
            catch (Exception ex) { return (false, $"CSV 읽기 오류: {ex.Message}", 0); }
        }

        // ── 시작 / 정지 ─────────────────────────────────────────────────
        public async Task StartAsync(MergeConfig cfg)
        {
            if (State != SimulatorState.Stopped) return;
            _cts = new CancellationTokenSource();
            _pauseGate.Set();
            Stats = new MergeStats { TotalRows = Rows.Count };
            SetState(SimulatorState.Running);
            _workerTask = Task.Run(() => WorkerLoop(cfg, _cts.Token));
            await Task.CompletedTask;
        }

        public void Pause()  { if (State == SimulatorState.Running)  { _pauseGate.Reset(); SetState(SimulatorState.Paused);  Emit("⏸ 머지 일시정지", LogLevel.Warning); } }
        public void Resume() { if (State == SimulatorState.Paused)   { _pauseGate.Set();   SetState(SimulatorState.Running); Emit("▶ 머지 재개",     LogLevel.Success); } }

        public async Task StopAsync()
        {
            if (State == SimulatorState.Stopped) return;
            _pauseGate.Set();
            _cts?.Cancel();
            if (_workerTask != null) await _workerTask.ConfigureAwait(false);
            SetState(SimulatorState.Stopped);
        }

        // ── 워커 ────────────────────────────────────────────────────────
        private void WorkerLoop(MergeConfig cfg, CancellationToken token)
        {
            try
            {
                // 사전 검증
                if (Rows.Count == 0)          { Emit("❌ CSV 데이터가 없습니다.", LogLevel.Error); return; }
                if (!File.Exists(cfg.SourceImageFile)) { Emit("❌ 소스 이미지가 없습니다.", LogLevel.Error); return; }
                if (string.IsNullOrEmpty(cfg.CellIdColumn))
                { Emit("❌ CellID 컬럼을 선택하세요.", LogLevel.Error); return; }

                Directory.CreateDirectory(cfg.OutputDirectory);
                string fmt  = $"D{cfg.DigitPadding}";
                string ext  = cfg.Extension.TrimStart('.');
                var    sw   = Stopwatch.StartNew();
                var    spSw = Stopwatch.StartNew();
                int    spN  = 0;
                int    loop = 0;

                Emit("═══════════════════════════════════════════", LogLevel.Info);
                Emit($"🔀 MERGE 시작", LogLevel.Info);
                Emit($"   📷 소스 이미지  : {cfg.SourceImageFile}", LogLevel.Info);
                Emit($"   📊 CSV(PLC)     : {cfg.CsvFile}", LogLevel.Info);
                Emit($"   🔑 CellID 컬럼  : [{cfg.CellIdColumn}]", LogLevel.Info);
                Emit($"   📁 출력 폴더    : {cfg.OutputDirectory}", LogLevel.Info);
                Emit($"   ⏱ 인터벌       : {cfg.IntervalMs}ms / 행", LogLevel.Info);
                Emit("═══════════════════════════════════════════", LogLevel.Info);

                do
                {
                    int startIdx = (loop == 0) ? cfg.StartRow : 0;

                    for (int i = startIdx; i < Rows.Count; i++)
                    {
                        if (token.IsCancellationRequested) goto Done;
                        _pauseGate.Wait(token);
                        if (token.IsCancellationRequested) goto Done;

                        var row = Rows[i];
                        Stats.CurrentRowIdx = i;

                        // ── CellID 추출 ──────────────────────────────
                        string cellId = row.Get(cfg.CellIdColumn).Trim();
                        if (string.IsNullOrEmpty(cellId))
                        {
                            Emit($"⚠ 행 {i + 1}: CellID 값이 비어있어 건너뜀", LogLevel.Warning);
                            continue;
                        }
                        Stats.CurrentCellId = cellId;

                        // ── 파일명 생성 ──────────────────────────────
                        string baseName = SanitizeFileName(cellId);
                        if (cfg.AddSeqSuffix)
                        {
                            string seq = !string.IsNullOrEmpty(cfg.SeqColumn)
                                ? SanitizeFileName(row.Get(cfg.SeqColumn))
                                : i.ToString(fmt);
                            baseName = $"{baseName}_{seq}";
                        }
                        if (cfg.AddTimestamp)
                            baseName = $"{baseName}_{DateTime.Now:yyyyMMddHHmmssff}";

                        string fname = $"{baseName}.{ext}";

                        // ── 하위 폴더 결정 ───────────────────────────
                        string outDir = cfg.OutputDirectory;
                        if (cfg.CreateSubFolders && !string.IsNullOrEmpty(cfg.SubFolderColumn))
                        {
                            string sub = SanitizeFileName(row.Get(cfg.SubFolderColumn));
                            if (!string.IsNullOrEmpty(sub))
                            {
                                outDir = Path.Combine(cfg.OutputDirectory, sub);
                                Directory.CreateDirectory(outDir);
                            }
                        }

                        string destPath = Path.Combine(outDir, fname);

                        // ── 덮어쓰기 체크 ────────────────────────────
                        if (!cfg.Overwrite && File.Exists(destPath))
                        {
                            Stats.DupSkipped++;
                            Emit($"⏭ 건너뜀 (이미 존재): {fname}", LogLevel.Warning);
                            continue;
                        }

                        // ── 이미지 복사 (핵심 머지 동작) ─────────────
                        try
                        {
                            File.Copy(cfg.SourceImageFile, destPath, overwrite: true);
                            Stats.OutputCount++;
                            Stats.LastOutputPath = destPath;
                            spN++;

                            // 부가 컬럼 정보
                            string extra = string.Join("  ", Columns
                                .Where(c => c != cfg.CellIdColumn)
                                .Select(c => $"{c}={row.Get(c)}")
                                .Take(3));

                            Emit($"✅ [{i + 1:N0}/{Rows.Count:N0}]  " +
                                 $"CellID: {cellId}  →  {fname}" +
                                 (string.IsNullOrEmpty(extra) ? "" : $"  |  {extra}"),
                                 LogLevel.Success);
                        }
                        catch (Exception ex)
                        {
                            Stats.ErrorCount++;
                            Emit($"❌ 행 {i + 1} 복사 실패: {ex.Message}", LogLevel.Error);
                        }

                        // ── 속도 계산 ────────────────────────────────
                        if (spSw.Elapsed.TotalSeconds >= 1.0)
                        {
                            Stats.SpeedFps = spN / spSw.Elapsed.TotalSeconds;
                            spN = 0; spSw.Restart();
                        }

                        Stats.ElapsedTime = sw.Elapsed;
                        Stats.ProgressPct = (double)(i + 1) / Rows.Count * 100.0;
                        StatsUpdated?.Invoke(Stats);

                        // ── 인터벌 대기 ──────────────────────────────
                        int rem = cfg.IntervalMs;
                        while (rem > 0 && !token.IsCancellationRequested)
                        {
                            _pauseGate.Wait(token);
                            Thread.Sleep(Math.Min(rem, 50));
                            rem -= 50;
                        }
                    }

                    loop++;
                    Stats.LoopCount = loop;
                    if (cfg.Loop && !token.IsCancellationRequested)
                        Emit($"🔁 루프 #{loop} 완료, 재시작", LogLevel.Warning);

                } while (cfg.Loop && !token.IsCancellationRequested);

                Done:;
                if (!token.IsCancellationRequested)
                {
                    Emit("═══════════════════════════════════════════", LogLevel.Info);
                    Emit($"🏁 MERGE 완료  |  출력: {Stats.OutputCount:N0}개  |  " +
                         $"오류: {Stats.ErrorCount}  |  건너뜀: {Stats.DupSkipped}  |  " +
                         $"경과: {Stats.ElapsedTime:hh\\:mm\\:ss}", LogLevel.Success);
                    Emit($"📁 출력 위치: {cfg.OutputDirectory}", LogLevel.Info);
                    Emit("═══════════════════════════════════════════", LogLevel.Info);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Emit($"❌ 치명적 오류: {ex.Message}", LogLevel.Error); }
            finally { StatsUpdated?.Invoke(Stats); SetState(SimulatorState.Stopped); }
        }

        // ── 헬퍼 ────────────────────────────────────────────────────────
        private static string[] SplitLine(string line, char delim)
        {
            var result  = new List<string>();
            bool inQ    = false;
            var  cur    = new StringBuilder();
            foreach (char ch in line)
            {
                if (ch == '"') { inQ = !inQ; continue; }
                if (ch == delim && !inQ) { result.Add(cur.ToString()); cur.Clear(); continue; }
                cur.Append(ch);
            }
            result.Add(cur.ToString());
            return result.ToArray();
        }

        private static string SanitizeFileName(string name)
        {
            char[] inv = Path.GetInvalidFileNameChars();
            return new string(name.Select(c => inv.Contains(c) ? '_' : c).ToArray());
        }

        private void Emit(string msg, LogLevel lvl)
            => LogEmitted?.Invoke(new LogEntry { Message = msg, Level = lvl });
        private void SetState(SimulatorState s) { State = s; StateChanged?.Invoke(s); }
    }
}
