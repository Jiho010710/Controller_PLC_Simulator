using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ImageSimulator
{
    // ── PLC 설정 ──────────────────────────────────────────────────────────
    public class PlcConfig
    {
        // CellID / 카운트
        public string Prefix        { get; set; } = "KOR2025";
        public long   StartCount    { get; set; } = 1000000000L; // 10자리 시작값
        public string LineCode      { get; set; } = "LINE01";
        public string ModelCode     { get; set; } = "MODEL_A";

        // TCP 서버
        public int    TcpPort       { get; set; } = 5000;
        public bool   UseTcp        { get; set; } = true;

        // CSV 파일 로그 (선택)
        public bool   WriteCsvLog   { get; set; } = true;
        public string OutputDirectory { get; set; } = "";
        public string CsvFileName   { get; set; } = "plc_output.csv";

        // 타이밍
        public int    IntervalMs    { get; set; } = 2000;
        public int    TotalCount    { get; set; } = 0;   // 0 = 무한
        public bool   Loop          { get; set; } = false;

        // OKNG / 카메라
        public int    OkNg          { get; set; } = 1;   // 1=OK, 0=NG
        public int    CamCount      { get; set; } = 1;   // 카메라 수
        public string PartName      { get; set; } = "PART"; // 파트명
    }

    // ── PLC 통계 ──────────────────────────────────────────────────────────
    public class PlcStats
    {
        public int      OutputCount   { get; set; }
        public string   LastCellId    { get; set; } = "";
        public string   LastCsvLine   { get; set; } = "";
        public double   SpeedFps      { get; set; }
        public TimeSpan ElapsedTime   { get; set; }
        public int      ErrorCount    { get; set; }
        public long     CurrentCount  { get; set; }
        public int      ConnectedClients { get; set; }
    }

    // ── PLC 시뮬레이터 ────────────────────────────────────────────────────
    public class PlcSimulator
    {
        private CancellationTokenSource?      _cts;
        private Task?                         _task;
        private Task?                         _tcpTask;
        private readonly ManualResetEventSlim _gate = new(true);
        private readonly List<TcpClient>      _clients = new();
        private readonly object               _lock = new();

        public SimulatorState State  { get; private set; } = SimulatorState.Stopped;
        public PlcStats       Stats  { get; private set; } = new();

        public event Action<LogEntry>?       LogEmitted;
        public event Action<PlcStats>?       StatsUpdated;
        public event Action<SimulatorState>? StateChanged;

        // ── 시작 ────────────────────────────────────────────────────────
        public async Task StartAsync(PlcConfig cfg)
        {
            if (State != SimulatorState.Stopped) return;
            _cts = new CancellationTokenSource();
            _gate.Set();

            lock (_lock) _clients.Clear();

            Stats = new PlcStats { CurrentCount = cfg.StartCount };
            SetState(SimulatorState.Running);

            // TCP 서버 별도 태스크
            if (cfg.UseTcp)
                _tcpTask = Task.Run(() => TcpServerLoop(cfg, _cts.Token));

            _task = Task.Run(() => WorkerLoop(cfg, _cts.Token));
            await Task.CompletedTask;
        }

        public void Pause()
        {
            if (State == SimulatorState.Running)
            { _gate.Reset(); SetState(SimulatorState.Paused); Emit("⏸ PLC 일시정지", LogLevel.Warning); }
        }
        public void Resume()
        {
            if (State == SimulatorState.Paused)
            { _gate.Set(); SetState(SimulatorState.Running); Emit("▶ PLC 재개", LogLevel.Success); }
        }

        public async Task StopAsync()
        {
            if (State == SimulatorState.Stopped) return;
            _gate.Set();
            _cts?.Cancel();

            lock (_lock)
                foreach (var c in _clients)
                    try { c.Close(); } catch { }

            if (_task    != null) await _task.ConfigureAwait(false);
            if (_tcpTask != null) await _tcpTask.ConfigureAwait(false);
            SetState(SimulatorState.Stopped);
        }

        // ── TCP 서버 루프 ────────────────────────────────────────────────
        private void TcpServerLoop(PlcConfig cfg, CancellationToken token)
        {
            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Any, cfg.TcpPort);
                listener.Start();
                Emit($"🌐 TCP 서버 시작  →  포트 {cfg.TcpPort} 대기 중...", LogLevel.Info);

                while (!token.IsCancellationRequested)
                {
                    // 논블로킹 Accept
                    if (!listener.Pending()) { Thread.Sleep(100); continue; }

                    var client = listener.AcceptTcpClient();
                    var ep     = client.Client.RemoteEndPoint;
                    Emit($"🔌 클라이언트 연결: {ep}", LogLevel.Success);

                    lock (_lock) _clients.Add(client);
                    Stats.ConnectedClients++;

                    // 연결 해제 감시
                    Task.Run(() =>
                    {
                        try { while (client.Connected && !token.IsCancellationRequested) Thread.Sleep(500); }
                        catch { }
                        finally
                        {
                            lock (_lock) _clients.Remove(client);
                            Stats.ConnectedClients = Math.Max(0, Stats.ConnectedClients - 1);
                            Emit($"🔌 클라이언트 해제: {ep}", LogLevel.Warning);
                        }
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Emit($"❌ TCP 서버 오류: {ex.Message}", LogLevel.Error);
            }
            finally
            {
                try { listener?.Stop(); } catch { }
                Emit("🌐 TCP 서버 종료", LogLevel.Info);
            }
        }

        // ── 메인 워커 ────────────────────────────────────────────────────
        private void WorkerLoop(PlcConfig cfg, CancellationToken token)
        {
            try
            {
                string csvPath = "";
                if (cfg.WriteCsvLog && !string.IsNullOrEmpty(cfg.OutputDirectory))
                {
                    Directory.CreateDirectory(cfg.OutputDirectory);
                    csvPath = Path.Combine(cfg.OutputDirectory, cfg.CsvFileName);
                    // 헤더
                    File.WriteAllText(csvPath,
                        "DATE_YEAR,DATE_MONTH,DATE_DAY,DATE_HOUR,DATE_MINUTE,DATE_SECOND," +
                        "CELL_COUNT_NO,CELL_ID_0,CELL_ID_1,CELL_ID_2,CELL_ID_3\n",
                        Encoding.UTF8);
                }

                Emit("══════════════════════════════════════════════════", LogLevel.Info);
                Emit("🏭 PLC 시뮬레이터 시작", LogLevel.Info);
                Emit($"   TCP 포트   : {cfg.TcpPort}", LogLevel.Info);
                Emit($"   시작 카운트: {cfg.StartCount}", LogLevel.Info);
                Emit($"   인터벌     : {cfg.IntervalMs}ms", LogLevel.Info);
                Emit($"   CSV 로그   : {(cfg.WriteCsvLog ? csvPath : "OFF")}", LogLevel.Info);
                Emit("══════════════════════════════════════════════════", LogLevel.Info);

                var sw   = Stopwatch.StartNew();
                var spSw = Stopwatch.StartNew();
                int spN  = 0;
                long cnt = cfg.StartCount;

                while (!token.IsCancellationRequested)
                {
                    _gate.Wait(token);
                    if (token.IsCancellationRequested) break;

                    var now = DateTime.Now;

                    // ── CSV 행 생성 (YAML 스펙 그대로) ───────────────
                    // CELL_ID 10자리 → 4분할: 3자리, 3자리, 2자리, 2자리
                    string countStr = cnt.ToString("D10");
                    int id0 = int.Parse(countStr.Substring(0, 3)); // 앞 3자리
                    int id1 = int.Parse(countStr.Substring(3, 3)); // 중간 3자리
                    int id2 = int.Parse(countStr.Substring(6, 2)); // 뒤 2자리
                    int id3 = int.Parse(countStr.Substring(8, 2)); // 끝 2자리

                    string csvLine =
                        $"{now.Year},{now.Month:D2},{now.Day:D2}," +
                        $"{now.Hour:D2},{now.Minute:D2},{now.Second:D2}," +
                        $"{cnt},{id0},{id1},{id2},{id3}";

                    // ── TCP 전송 (STX + CSV) ──────────────────────────
                    byte[] payload = BuildPacket(csvLine);
                    int sent = 0;

                    lock (_lock)
                    {
                        var dead = new List<TcpClient>();
                        foreach (var client in _clients)
                        {
                            try
                            {
                                if (!client.Connected) { dead.Add(client); continue; }
                                client.GetStream().Write(payload, 0, payload.Length);
                                sent++;
                            }
                            catch { dead.Add(client); }
                        }
                        foreach (var d in dead) _clients.Remove(d);
                    }

                    // ── CSV 파일 로그 ─────────────────────────────────
                    if (cfg.WriteCsvLog && !string.IsNullOrEmpty(csvPath))
                        try { File.AppendAllText(csvPath, csvLine + "\n", Encoding.UTF8); }
                        catch { }

                    Stats.OutputCount++;
                    Stats.LastCellId  = countStr;
                    Stats.LastCsvLine = csvLine;
                    Stats.CurrentCount = cnt;
                    spN++;

                    string tcpMark = sent > 0 ? $"  📡→{sent}클라" : "  (클라 없음)";
                    Emit($"📤 [{Stats.OutputCount:N0}]  카운트: {countStr}  →  " +
                         $"ID: {id0},{id1},{id2},{id3}{tcpMark}", LogLevel.Success);

                    // 속도
                    if (spSw.Elapsed.TotalSeconds >= 1.0)
                    {
                        Stats.SpeedFps = spN / spSw.Elapsed.TotalSeconds;
                        spN = 0; spSw.Restart();
                    }
                    Stats.ElapsedTime = sw.Elapsed;
                    StatsUpdated?.Invoke(Stats);

                    // 총 개수 체크
                    if (cfg.TotalCount > 0 && Stats.OutputCount >= cfg.TotalCount)
                    {
                        Emit($"🏁 목표 달성: {cfg.TotalCount:N0}개", LogLevel.Success);
                        if (!cfg.Loop) break;
                        cnt = cfg.StartCount;
                        Emit("🔁 루프 재시작", LogLevel.Warning);
                        continue;
                    }

                    cnt++;

                    // 인터벌 대기
                    int rem = cfg.IntervalMs;
                    while (rem > 0 && !token.IsCancellationRequested)
                    {
                        _gate.Wait(token);
                        Thread.Sleep(Math.Min(rem, 50));
                        rem -= 50;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Emit($"❌ 치명적 오류: {ex.Message}", LogLevel.Error); }
            finally
            {
                StatsUpdated?.Invoke(Stats);
                Emit($"⏹ PLC 종료  |  총 {Stats.OutputCount:N0}개 출력  |  경과: {Stats.ElapsedTime:hh\\:mm\\:ss}", LogLevel.Info);
                SetState(SimulatorState.Stopped);
            }
        }

        // ── STX + CSV 패킷 생성 ──────────────────────────────────────────
        // YAML: require_stx: true
        private static byte[] BuildPacket(string csvLine)
        {
            const byte STX = 0x02;
            const byte ETX = 0x03;
            var body = Encoding.UTF8.GetBytes(csvLine);
            var pkt  = new byte[body.Length + 2];
            pkt[0] = STX;
            Buffer.BlockCopy(body, 0, pkt, 1, body.Length);
            pkt[^1] = ETX;
            return pkt;
        }

        private void Emit(string msg, LogLevel lvl)
            => LogEmitted?.Invoke(new LogEntry { Message = msg, Level = lvl });
        private void SetState(SimulatorState s) { State = s; StateChanged?.Invoke(s); }
    }
}
