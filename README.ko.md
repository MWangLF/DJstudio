# DJstudio - FFXIV 음악 재생 · 가사 · 액션 오디오 교체 플러그인

<p>
  <a href="README.md"><img alt="中文" src="https://img.shields.io/badge/%E4%B8%AD%E6%96%87-lightgrey?style=flat-square"></a>
  <a href="README.en.md"><img alt="English" src="https://img.shields.io/badge/English-lightgrey?style=flat-square"></a>
  <a href="README.ja.md"><img alt="日本語" src="https://img.shields.io/badge/%E6%97%A5%E6%9C%AC%E8%AA%9E-lightgrey?style=flat-square"></a>
  <a href="README.ko.md"><img alt="한국어" src="https://img.shields.io/badge/%ED%95%9C%EA%B5%AD%EC%96%B4-blue?style=flat-square"></a>
</p>

<p>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Release" src="https://img.shields.io/github/v/release/MWangLF/DJstudio?style=flat-square&label=Release&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/MWangLF/DJstudio/total?style=flat-square&label=Downloads&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio"><img alt="Repo" src="https://img.shields.io/badge/GitHub-DJstudio-blue?style=flat-square"></a>
</p>

> **최신 버전 [0.1.3.0](https://github.com/MWangLF/DJstudio/releases/tag/v0.1.3.0)** · [변경 기록](CHANGELOG.md) · [설치 및 업데이트](#설치-및-업데이트) · [이슈 제보](https://github.com/MWangLF/DJstudio/issues)

**DJstudio**는 FFXIV용 Dalamud 오디오 플러그인입니다. 중국어 간체·영어·일본어·한국어 4개 국어 UI를 지원합니다(기본값은 게임 클라이언트 언어 자동 연동, 설정에서 언제든 즉시 전환 가능). FFmpeg 없이 동작하는 완전 내장 오디오 코덱을 기반으로 로컬 보관함, 온라인 음악 검색, NetEase 공개 목록 가져오기, 재생 대기열 관리, 확장형 바이닐 가사 미리보기, 독립 플로팅 가사, 실시간 가사 편집기, Honorific 가사 칭호 연동, Penumbra 액션/감정표현 오디오 교체 및 Lightless 기반 Pulsar 동기화 방송을 제공합니다.

## 주요 기능

- **다크 퍼플 3단 UI 및 미니 플레이어**
  - Brio Dark 기반 3단 레이아웃(탐색 / 콘텐츠 / 재생 대기열)을 제공하며, 재생 상태와 진행도를 유지한 채 부드러운 페이드 애니메이션으로 미니 플레이어로 접을 수 있습니다.
  - 동일 파일명 이미지·내장 아트워크·폴더 커버·온라인 앨범 커버를 자동으로 불러옵니다. 재생 중인 곡을 대기열 상단에 고정하고 중복 추가를 자동 건너뛰며, 드래그 정렬·하단 바 드롭 즉시 재생 및 순차 / 셔플 / 전체 반복 / 한 곡 반복 모드를 지원합니다.
- **바이닐 가사 미리보기 · 플로팅 가사 · 실시간 편집기**
  - **가사 미리보기**: 좌측 하단 앨범 커버나 타임라인 가사 버튼을 클릭하면 제자리에서 부드럽게 펼쳐집니다. *표준 / 바이닐 × 앰비언트 / 전체 커버* 및 순수 *가사* 총 5가지 모드와 회전하는 바이닐, 톤암 애니메이션, 커버 대표색 배경 렌더링을 지원합니다.
  - **플로팅 가사**: 항상 위 표시, 클릭 통과 잠금(상단 잠금 위치 근처 호버 시 잠금 해제 버튼 페이드 인, 화면 가장자리/외곽 위치 유지), 호버 퀵 툴바, 시스템 글꼴/크기/굵기/외곽선, 한 줄/두 줄, 가로/세로 배치, 정렬, 색상 프리셋(기본 DJ 퍼플) 및 노래방 스타일 진행 색상 채우기를 지원합니다.
  - **실시간 가사 편집기**: 독립 보조 편집 창에서 사이드바 타임스탬프와 순수 가사 텍스트를 분리 입력할 수 있으며, 하단 동기화 타임라인의 원클릭 「타임스탬프 찍고 다음 줄」을 지원합니다. 다운로드 가사, `DJstudio/Lyrics`, 로컬 `.lrc`, 일반 텍스트 불러오기 및 실시간 미리보기·Honorific 반영을 지원합니다.
- **캐릭터 음악 타임라인 및 Honorific 가사 칭호**
  - 하단 타임라인이 내 캐릭터에서 재생 중인 모드 음원의 진행도와 SCD 루프 구간을 실시간으로 추적합니다(수동 발동 액션 포함).
  - [Honorific](https://github.com/Caraxi/Honorific)과 연동해 곡명 또는 동기화 가사를 칭호로 표시합니다(단일 곡 바인딩, 공용 가사, 동일 파일명 자동 일치 지원, [예시 LRC](Examples/称号同步示例.lrc) 포함). DJstudio가 교체한 로컬 오디오, Pulsar 대기열, Beefweb 재생에만 적용됩니다.
- **Penumbra 액션 오디오 교체 · 프리셋 및 임시 모드 연동**
  - 감정표현/액션을 검색해 기존 `.scd` 오디오 경로를 해석하거나 새 독립 경로를 생성하고, `.pap` / `.tmb` 타임라인에 사운드 이벤트를 무손실 주입합니다. 다른 원본 모드를 수정하지 않으며 오래된 파일을 자동 정리합니다.
  - 액션 프리셋 관리(프리셋별로 액션·경로·연동 모드 저장) 및 Penumbra V5 임시 모드 연동(활성화 전환·우선순위·단일/다중 옵션 그룹 설정, 현재 활성화된 모드 일괄 가져오기 지원; 비활성화·모드 전환·언로드 시 자동 복원)을 지원합니다.
  - 앵커 교체 모드는 기본적으로 루프 SCD를 생성하며(재생 순서와 분리, 마지막 곡은 다음 곡이 추가될 때까지 루프 대기), 게시·캐릭터 리드로우·액션 발동을 자동 수행합니다. NAudio / NVorbis / Media Foundation 디코딩 및 순수 관리형 Ogg Vorbis / MS ADPCM 인코딩이 기본 내장되어 있습니다.
- **온라인 검색 · 사용자 지정 음원 · 로컬 저장소**
  - 기본으로 [GD Music Studio](https://music.gdstudio.xyz/) 공개 개발자 API에 연결되며(NetEase HTTP 521–524 시 공개 백업 경로 자동 전환), NetEase 공개 앨범/재생목록(최대 5,000곡) 가져오기와 사용자 지정 GD 호환 / JSON GET 음원 추가를 지원합니다.
  - 단일 `DJstudio` 폴더 아래에서 최근 재생 캐시(`Cache`), SCD 재사용 캐시(`ScdCache`, 동일 곡·동일 옵션의 중복 인코딩을 건너뛰고 동기화 해시 안정화), 허가된 다운로드(`Downloads`), 편집된 가사(`Lyrics`)를 관리합니다. **GD 공개 약관은 다운로드·재배포·상업적 이용을 금지하므로, 명시적 권한이 있는 콘텐츠에만 저장·캐시·공유 기능을 사용하세요.**
- **Pulsar 동기화 방송 및 Beefweb 연동**
  - Lightless Sync를 통해 연결되고 동기화가 허용된 Pulsar 사용자에게 오디오·곡명·재생 진행도를 방송합니다(기본값 비활성화, 로컬 경로 미전송, 종료 시 임시 파일 자동 삭제).
  - 로컬 foobar2000의 [Beefweb](https://github.com/hyperblast/beefweb) 재생 상태 연동 및 제어(SSE 실시간 업데이트 지원, 비밀번호는 메모리에만 보관)를 선택적으로 지원합니다.

## 명령어

- `/djstudio`: 메인 창 열기 또는 복원
- `/djstudio lyrics`: 독립 플로팅 가사 켜기/끄기
- `/djstudio lock` / `/djstudio unlock`: 플로팅 가사 잠금 또는 잠금 해제

## 설치 및 업데이트

**Dalamud API 15 / .NET 10**이 필요합니다. 액션 교체에는 [Penumbra](https://github.com/xivdev/Penumbra), 가사 칭호에는 [Honorific](https://github.com/Caraxi/Honorific), Pulsar 송신 측에는 Lightless가 필요합니다.

### 📦 Dalamud 사용자 지정 저장소로 설치 (권장)

1. 게임 내에서 `/xlsettings`를 입력하고 **실험적 기능(Experimental)** 탭으로 이동합니다.
2. **사용자 지정 플러그인 저장소**에 아래 주소를 추가하고 활성화한 뒤 저장합니다:
   ```text
   https://raw.githubusercontent.com/MWangLF/Blackest-Night/main/repo.json
   ```
3. `/xlplugins`를 열고 **DJstudio**를 검색하여 설치 또는 업데이트합니다.
4. `/djstudio`를 입력해 메인 창을 엽니다.

### 🛠️ 수동 설치 (개발 플러그인)

1. [Releases](https://github.com/MWangLF/DJstudio/releases)에서 최신 압축 파일을 받아 모든 파일을 압축 해제합니다(포함된 의존 DLL 전부 유지).
2. `/xlsettings` → **실험적 기능** → `Dev Plugin Locations`에 `DJstudio.dll` 전체 경로를 추가합니다.
3. `/xlplugins` → **개발 도구**에서 DJstudio를 활성화합니다.

## 피드백 및 지원

버그 제보나 기능 제안은 [Issues](https://github.com/MWangLF/DJstudio/issues)에 등록해 주세요. 상세한 버전별 변경 사항은 [CHANGELOG.md](CHANGELOG.md)에서 확인할 수 있습니다.

## 소스에서 빌드

.NET 10 SDK 및 Dalamud(API 15)가 필요합니다:

```bat
dotnet build DJstudio.sln -c Release -p:Platform=x64 -p:DalamudLibPath=%APPDATA%\XIVLauncherCN\addon\Hooks\dev\
```

## 감사의 말

- [WayuSama/Pulsar](https://github.com/WayuSama/Pulsar) & [GD Music Studio](https://music.gdstudio.xyz/): 온라인 검색 설계 및 공개 개발자 API
- [Pulsar](https://github.com/Drovolon/Pulsar) / [Lightless](https://git.lightless-sync.org/Lightless-Sync/LightlessClient) / [Beefweb](https://github.com/hyperblast/beefweb): 동기화 방송 및 foobar2000 제어 연동
- [Aetherphone](https://gitlab.com/aetherphone/ffxiv-aetherphone) / [Honorific](https://github.com/Caraxi/Honorific): 임시 곡명 및 동기화 가사 칭호 연동
- [Penumbra](https://github.com/xivdev/Penumbra) / [Dalamud VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor): 모드 IPC, SCD 및 액션 리소스 포맷 참고
- [NAudio](https://github.com/naudio/NAudio) / [NVorbis](https://github.com/ioctlLR/NVorbis) / [.NET Ogg Vorbis Encoder](https://github.com/SteveLillis/.NET-Ogg-Vorbis-Encoder) / [Blake3.NET](https://github.com/xoofx/Blake3.NET): 오디오 코덱 및 해시 계산
