using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ImageSimulator
{
    // ── CSV 행 ────────────────────────────────────────────────────────────
    public class CsvRow
    {
        public int                          RowIndex  { get; init; }
        public Dictionary<string, string>   Fields    { get; init; } = new();

        public string Get(string col)
            => Fields.TryGetValue(col, out var v) ? v : "";
    }

    // ── CSV 리플레이 설정 ─────────────────────────────────────────────────
    public class CsvReplayConfig
    {
        public string   SourceFile       { get; set; } = "";  // 복사할 소스 이미지
        public string   CsvFile          { get; set; } = "";  // 외부 CSV 경로
        public string   OutputDirectory  { get; set; } = "";
        public string   Extension        { get; set; } = "jpg";
        public char     Delimiter        { get; set; } = ',';

        // 컬럼 매핑
        public string   FileNameColumn   { get; set; } = "";  // 파일명에 쓸 컬럼
        public string   CellIdColumn     { get; set; } = "";  // CELLID 로그용
        public string   CountColumn      { get; set; } = "";  // 카운트 로그용

        // 재생 제어
        public int      IntervalMs       { get; set; } = 1000; // 행당 딜레이
        public bool     Loop             { get; set; } = false; // 끝나면 처음부터
        public bool     Overwrite        { get; set; } = true;
        public int      StartRow         { get; set; } = 0;    // 0=처음부터
        public bool     UseRowIndexAsSeq { get; set; } = false; // 파일명에 행번호 사용
        public int      DigitPadding     { get; set; } = 7;
    }

    // ── CSV 리플레이 통계 ─────────────────────────────────────────────────
    public class CsvReplayStats
    {
        public int      TotalRows        { get; set; }
        public int      CurrentRow       { get; set; }
        public int      ProcessedCount   { get; set; }
        public int      ErrorCount       { get; set; }
        public double   ProgressPct      { get; set; }
        public string   LastCellId       { get; set; } = "";
        public string   LastFileName     { get; set; } = "";
        public TimeSpan ElapsedTime      { get; set; }
        public int      LoopCount        { get; set; }
    }

    // ── 엔진 ─────────────────────────────────────────────────────────────
    public class CsvReplayEngine
    {
        private CancellationTokenSource?      _cts;
        private Task?                         _workerTask;
        private readonly ManualResetEventSlim _pauseGate = new(true);

        public SimulatorState   State { get; private set; } = SimulatorState.Stopped;
        public CsvReplayStats   Stats { get; private set; } = new();
        public List<string>     Columns { get; private set; } = new();
        public List<CsvRow>     Rows    { get; private set; } = new();

        public event Action<LogEntry>?         LogEmitted;
        public event Action<CsvReplayStats>?   StatsUpdated;
        public event Action<SimulatorState>?   StateChanged;

        // ── CSV 미리 읽기 ───────────────────────────────────────────────
        public (bool ok, string msg, int rowCount) LoadCsv(string path, char delimiter = ',')
        {
            try
            {
                var lines = File.ReadAllLines(path);
                if (lines.Length < 2) return (false, "CSV에 데이터가 없습니다.", 0);

                string[] headers = lines[0].Split(delimiter);
                Columns = headers.Select(h => h.Trim('"', ' ')).ToList();

                Rows = new List<CsvRow>();
                for (int i = 1; i < lines.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(lines[i])) continue;
                    string[] vals = SplitCsvLine(lines[i], delimiter);
                    var fields = new Dictionary<string, string>();
                    for (int c = 0; c < Columns.Count; c++)
                        fields[Columns[c]] = c < vals.Length ? vals[c].Trim('"', ' ') : "";
                    Rows.Add(new CsvRow { RowIndex = i - 1, Fields = fields });
                }
                return (true, $"✅ {Rows.Count:N0}행, {Columns.Count}개 컬럼 로드됨", Rows.Count);
            }
            catch (Exception ex)
            {
                return (false, $"CSV 읽기 오류: {ex.Message}", 0);
            }
        }

        // ── 시작 / 일시정지 / 종료 ──────────────────────────────────────
        public async Task StartAsync(CsvReplayConfig cfg)
        {
            if (State != SimulatorState.Stopped) return;
            _cts = new CancellationTokenSource();
            _pauseGate.Set();
            Stats = new CsvReplayStats { TotalRows = Rows.Count };
            SetState(SimulatorState.Running);
            _workerTask = Task.Run(() => WorkerLoop(cfg, _cts.Token));
            await Task.CompletedTask;
        }

        public void Pause()
        {
            if (State != SimulatorState.Running) return;
            _pauseGate.Reset();
            SetState(SimulatorState.Paused);
            Emit("⏸ CSV 리플레이 일시정지", LogLevel.Warning);
        }

        public void Resume()
        {
            if (State != SimulatorState.Paused) return;
            _pauseGate.Set();
            SetState(SimulatorState.Running);
            Emit("▶ CSV 리플레이 재개", LogLevel.Success);
        }

        public async Task StopAsync()
        {
            if (State == SimulatorState.Stopped) return;
            _pauseGate.Set();
            _cts?.Cancel();
            if (_workerTask != null) await _workerTask.ConfigureAwait(false);
            SetState(SimulatorState.Stopped);
        }

        // ── 워커 ────────────────────────────────────────────────────────
        private void WorkerLoop(CsvReplayConfig cfg, CancellationToken token)
        {
            try
            {
                if (Rows.Count == 0) { Emit("❌ CSV 데이터가 없습니다. 먼저 CSV를 불러오세요.", LogLevel.Error); return; }
                if (!File.Exists(cfg.SourceFile)) { Emit("❌ 소스 이미지 파일이 없습니다.", LogLevel.Error); return; }

                Directory.CreateDirectory(cfg.OutputDirectory);
                string fmt = $"D{cfg.DigitPadding}";

                Emit($"🎬 CSV 리플레이 시작  |  {Rows.Count:N0}행  |  {cfg.IntervalMs}ms/행", LogLevel.Info);
                Emit($"📄 CSV: {cfg.CsvFile}", LogLevel.Info);
                Emit($"📁 출력: {cfg.OutputDirectory}", LogLevel.Info);
                if (!string.IsNullOrEmpty(cfg.FileNameColumn))
                    Emit($"🔑 파일명 컬럼: [{cfg.FileNameColumn}]", LogLevel.Info);
                if (cfg.Loop) Emit("🔁 루프 모드 활성화", LogLevel.Warning);

                var sw = Stopwatch.StartNew();
                int loopCount = 0;

                do
                {
                    int startIdx = (loopCount == 0) ? cfg.StartRow : 0;

                    for (int i = startIdx; i < Rows.Count; i++)
                    {
                        if (token.IsCancellationRequested) goto Done;
                        _pauseGate.Wait(token);
                        if (token.IsCancellationRequested) goto Done;

                        var row = Rows[i];
                        Stats.CurrentRow = i;

                        // ─ 파일명 결정 ─
                        string baseName;
                        if (!string.IsNullOrEmpty(cfg.FileNameColumn) && row.Fields.ContainsKey(cfg.FileNameColumn))
                        {
                            string colVal = row.Get(cfg.FileNameColumn);
                            baseName = cfg.UseRowIndexAsSeq
                                ? $"{colVal}_{row.RowIndex.ToString(fmt)}"
                                : SanitizeFileName(colVal);
                        }
                        else
                        {
                            baseName = row.RowIndex.ToString(fmt);
                        }

                        string fname = $"{baseName}.{cfg.Extension.Trim('.')}";
                        string dest  = Path.Combine(cfg.OutputDirectory, fname);

                        if (!cfg.Overwrite && File.Exists(dest))
                        {
                            Stats.ProcessedCount++;
                            continue;
                        }

                        try
                        {
                            File.Copy(cfg.SourceFile, dest, true);
                            Stats.ProcessedCount++;

                            // 로그용 필드 추출
                            string cellId = !string.IsNullOrEmpty(cfg.CellIdColumn) ? row.Get(cfg.CellIdColumn) : "";
                            string count  = !string.IsNullOrEmpty(cfg.CountColumn)  ? row.Get(cfg.CountColumn)  : "";
                            Stats.LastCellId   = cellId;
                            Stats.LastFileName = fname;

                            // 짧은 로그 (매 10행마다 + 첫행)
                            if (i % 10 == 0 || i == 0)
                            {
                                string info = string.Join("  |  ", new[]
                                {
                                    !string.IsNullOrEmpty(cellId) ? $"ID: {cellId}" : "",
                                    !string.IsNullOrEmpty(count)  ? $"CNT: {count}"  : "",
                                    $"행 {i + 1}/{Rows.Count}"
                                }.Where(s => !string.IsNullOrEmpty(s)));
                                Emit($"✅ {fname}  ←  {info}", LogLevel.Success);
                            }
                        }
                        catch (Exception ex)
                        {
                            Stats.ErrorCount++;
                            Emit($"❌ 행 {i + 1} 오류: {ex.Message}", LogLevel.Error);
                        }

                        // 통계 갱신
                        Stats.ElapsedTime  = sw.Elapsed;
                        Stats.ProgressPct  = Rows.Count > 0 ? (double)(i + 1) / Rows.Count * 100.0 : 0;
                        StatsUpdated?.Invoke(Stats);

                        // 인터벌 대기
                        int rem = cfg.IntervalMs;
                        while (rem > 0 && !token.IsCancellationRequested)
                        {
                            _pauseGate.Wait(token);
                            Thread.Sleep(Math.Min(rem, 50));
                            rem -= 50;
                        }
                    }

                    loopCount++;
                    Stats.LoopCount = loopCount;
                    if (cfg.Loop && !token.IsCancellationRequested)
                        Emit($"🔁 루프 #{loopCount} 완료 — 처음부터 재시작", LogLevel.Warning);

                } while (cfg.Loop && !token.IsCancellationRequested);

                Done:;
                if (!token.IsCancellationRequested)
                    Emit($"🏁 CSV 리플레이 완료  |  처리: {Stats.ProcessedCount:N0}행  |  오류: {Stats.ErrorCount}", LogLevel.Success);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Emit($"❌ 치명적 오류: {ex.Message}", LogLevel.Error); }
            finally
            {
                StatsUpdated?.Invoke(Stats);
                SetState(SimulatorState.Stopped);
            }
        }

        // ── 헬퍼 ────────────────────────────────────────────────────────
        private static string[] SplitCsvLine(string line, char delimiter)
        {
            // 따옴표 안의 구분자 무시하는 간단한 CSV 파서
            var result  = new List<string>();
            bool inQuote = false;
            var  current = new System.Text.StringBuilder();

            foreach (char ch in line)
            {
                if (ch == '"') { inQuote = !inQuote; continue; }
                if (ch == delimiter && !inQuote)
                { result.Add(current.ToString()); current.Clear(); continue; }
                current.Append(ch);
            }
            result.Add(current.ToString());
            return result.ToArray();
        }

        private static string SanitizeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        }

        private void Emit(string msg, LogLevel lvl)
            => LogEmitted?.Invoke(new LogEntry { Message = msg, Level = lvl });
        private void SetState(SimulatorState s) { State = s; StateChanged?.Invoke(s); }
    }
}
