# ⚡ Image Simulator Pro

Python 이미지 생성 시뮬레이터의 C# WPF 버전입니다.
다크 테마 UI, 실시간 통계, 활동 로그 등 다양한 기능이 포함되어 있습니다.

---

## 🛠 빌드 요구사항

| 항목 | 버전 |
|------|------|
| .NET SDK | 8.0 이상 |
| 운영체제 | Windows 10 / 11 |
| IDE | Visual Studio 2022 또는 VS Code + C# Ext |

---

## 🚀 빌드 및 실행 방법

### Visual Studio 2022
1. `ImageSimulator.csproj` 파일을 Visual Studio에서 열기
2. `F5` 또는 상단 ▶ 버튼 클릭

### 커맨드 라인 (.NET CLI)
```bash
cd ImageSimulator
dotnet run
```

### EXE 단독 배포 파일 생성
```bash
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```
→ `bin\Release\net8.0-windows\win-x64\publish\ImageSimulator.exe` 생성

---

## ✨ 주요 기능

| 기능 | 설명 |
|------|------|
| 소스 이미지 선택 | 미리보기 썸네일 포함 |
| 출력 폴더 설정 | 폴더 열기 버튼 포함 |
| 파일 접두사 | 커스텀 접두사 (예: `cam1_0000001.jpg`) |
| 확장자 선택 | jpg, jpeg, png, bmp, tiff, webp |
| 자릿수 패딩 | 4~8자리 선택 가능 |
| 배치 크기 | 슬라이더로 1~50개 조정 |
| 인터벌 | 슬라이더 + 빠른 설정 버튼 (50ms~30초) |
| 시작 번호 | 원하는 번호부터 시작 |
| 최대 파일 수 | 0 = 무한, n = n개 생성 후 자동 종료 |
| 덮어쓰기 | ON/OFF 토글 |
| 실시간 통계 | 총 생성 수, 속도, 경과 시간, 폴더 크기 |
| 진행률 바 | 최대 파일 수 설정 시 표시 |
| 활동 로그 | 색상 구분, 필터, 자동 스크롤, 내보내기 |
| 일시정지/재개 | 생성 중 언제든 일시정지 가능 |

---

## 📁 프로젝트 구조

```
ImageSimulator/
├── ImageSimulator.csproj   # 프로젝트 파일 (.NET 8 WPF)
├── App.xaml                # 앱 진입점
├── App.xaml.cs
├── MainWindow.xaml         # UI 정의 (다크 테마)
├── MainWindow.xaml.cs      # UI 이벤트 핸들러
├── SimulatorEngine.cs      # 핵심 생성 로직 (백그라운드 스레드)
└── README.md
```

---

## 💡 원본 Python 코드와 비교

| Python | C# WPF |
|--------|--------|
| `shutil.copy2()` | `File.Copy()` |
| `while True` + `time.sleep()` | `Task.Run` + `CancellationToken` |
| 콘솔 `print()` | 실시간 로그 패널 |
| 하드코딩 경로 | GUI로 선택 |
| 고정 배치/인터벌 | 슬라이더로 실시간 조정 |

---

## 🔧 추가 커스터마이징

`SimulatorConfig`에서 동작을 변경할 수 있습니다:

```csharp
var cfg = new SimulatorConfig {
    SourceFile      = "D:\\00001.jpg",
    OutputDirectory = "D:\\data\\cam1",
    BatchSize       = 3,
    IntervalMs      = 2000,
    StartingIndex   = 1,
    MaxFiles        = 0,   // 0 = 무한
    Overwrite       = true,
    FilePrefix      = "",  // "" = 접두사 없음
    DigitPadding    = 7,   // 0000001 형식
    Extension       = "jpg"
};
```
