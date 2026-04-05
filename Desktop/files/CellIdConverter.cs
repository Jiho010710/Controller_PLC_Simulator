using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ImageSimulator
{
    /// <summary>
    /// PLC/CELLID 변환 유틸리티
    /// Siemens S7, Mitsubishi Q/iQ-R 등 산업용 PLC와의
    /// CELLID ASCII↔HEX 통신 디버깅용 헬퍼 클래스
    /// </summary>
    public static class CellIdConverter
    {
        // ── ASCII → HEX ──────────────────────────────────────────────────
        /// <summary>ASCII 문자열을 16진수 바이트 문자열로 변환 (공백 구분)</summary>
        public static string AsciiToHex(string ascii, string separator = " ")
        {
            if (string.IsNullOrEmpty(ascii)) return "";
            return string.Join(separator,
                Encoding.ASCII.GetBytes(ascii).Select(b => b.ToString("X2")));
        }

        // ── HEX → ASCII ──────────────────────────────────────────────────
        /// <summary>16진수 문자열을 ASCII 문자열로 변환 (공백/구분자 자동 처리)</summary>
        public static string HexToAscii(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return "";

            // 공백, 대시, 콤마 등 구분자 제거
            string clean = Regex.Replace(hex, @"[\s\-,:]", "");

            if (!IsValidHex(clean)) throw new FormatException("올바르지 않은 HEX 형식입니다.");
            if (clean.Length % 2 != 0) throw new FormatException("HEX 길이는 짝수여야 합니다.");

            var bytes = new byte[clean.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(clean.Substring(i * 2, 2), 16);

            // 출력 불가능한 문자는 '·' 로 표시
            return new string(Encoding.ASCII.GetString(bytes)
                .Select(c => c >= 0x20 && c < 0x7F ? c : '·').ToArray());
        }

        // ── PLC 워드 변환 ─────────────────────────────────────────────────
        /// <summary>
        /// HEX 바이트 문자열을 16비트 PLC 워드 배열로 변환
        /// bigEndian=true → Siemens S7 기본값 (MSB first)
        /// bigEndian=false → Little-endian (Mitsubishi 일부 모드)
        /// </summary>
        public static List<PlcWord> ToPlcWords(string hex, bool bigEndian = true)
        {
            string clean = Regex.Replace(hex, @"[\s\-,:]", "");
            if (!IsValidHex(clean)) throw new FormatException("올바르지 않은 HEX 형식입니다.");

            // 홀수 바이트면 패딩
            if (clean.Length % 2 != 0) clean += "0";

            var bytes = new List<byte>();
            for (int i = 0; i < clean.Length; i += 2)
                bytes.Add(Convert.ToByte(clean.Substring(i, 2), 16));

            // 바이트가 홀수면 패딩
            if (bytes.Count % 2 != 0) bytes.Add(0x00);

            var words = new List<PlcWord>();
            for (int i = 0; i < bytes.Count; i += 2)
            {
                byte hi = bigEndian ? bytes[i]     : bytes[i + 1];
                byte lo = bigEndian ? bytes[i + 1] : bytes[i];
                ushort val = (ushort)((hi << 8) | lo);

                words.Add(new PlcWord
                {
                    Index      = i / 2,
                    HiByte     = hi,
                    LoByte     = lo,
                    WordValue  = val,
                    HiChar     = hi >= 0x20 && hi < 0x7F ? (char)hi : '·',
                    LoChar     = lo >= 0x20 && lo < 0x7F ? (char)lo : '·',
                    BigEndian  = bigEndian
                });
            }
            return words;
        }

        // ── 검증 ─────────────────────────────────────────────────────────
        public static bool IsValidHex(string hex)
            => !string.IsNullOrEmpty(hex) && Regex.IsMatch(hex, @"^[0-9A-Fa-f]+$");

        // ── 포맷 헬퍼 ────────────────────────────────────────────────────
        /// <summary>HEX 바이트를 N바이트마다 공백 삽입해 출력</summary>
        public static string FormatHex(string rawHex, int groupSize = 2, string sep = " ")
        {
            string clean = Regex.Replace(rawHex, @"[\s\-,:]", "").ToUpper();
            if (clean.Length % 2 != 0) clean = "0" + clean;

            var parts = new List<string>();
            for (int i = 0; i < clean.Length; i += groupSize * 2)
                parts.Add(clean.Substring(i, Math.Min(groupSize * 2, clean.Length - i)));
            return string.Join(sep, parts);
        }

        /// <summary>CELLID 형식 유효성 검사 (영문+숫자, 4~32자)</summary>
        public static (bool ok, string msg) ValidateCellId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return (false, "CELLID가 비어 있습니다.");
            if (id.Length < 4 || id.Length > 32)
                return (false, $"길이 오류: {id.Length}자 (4~32자)");
            if (!Regex.IsMatch(id, @"^[A-Za-z0-9_\-]+$"))
                return (false, "허용 문자: 영문, 숫자, -, _");
            return (true, $"유효 ✔  ({id.Length}자, {id.Length}바이트)");
        }

        /// <summary>Siemens DB 레지스터 표현식 생성 (DB번호, 시작 워드 오프셋)</summary>
        public static string ToSiemensDbString(string hex, int dbNumber = 1, int startOffset = 0)
        {
            var words = ToPlcWords(hex);
            var sb = new StringBuilder();
            foreach (var w in words)
                sb.AppendLine($"DB{dbNumber}.DBW{(startOffset + w.Index * 2)} := W#16#{w.HiByte:X2}{w.LoByte:X2};");
            return sb.ToString().TrimEnd();
        }
    }

    public class PlcWord
    {
        public int    Index     { get; init; }
        public byte   HiByte   { get; init; }
        public byte   LoByte   { get; init; }
        public ushort WordValue { get; init; }
        public char   HiChar   { get; init; }
        public char   LoChar   { get; init; }
        public bool   BigEndian { get; init; }

        public string HexStr   => $"{HiByte:X2}{LoByte:X2}";
        public string DecStr   => WordValue.ToString();
        public string AsciiStr => $"{HiChar}{LoChar}";
        public string DbwStr   => $"W#16#{HexStr}";
        public override string ToString() => $"[W{Index}] {HexStr}  DEC:{DecStr,-6} ASCII:'{AsciiStr}'  {DbwStr}";
    }
}
