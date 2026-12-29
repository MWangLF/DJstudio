# DJstudio - FFXIV 音楽再生・歌詞表示・アクション音声置換プラグイン

<p>
  <a href="README.md"><img alt="中文" src="https://img.shields.io/badge/%E4%B8%AD%E6%96%87-lightgrey?style=flat-square"></a>
  <a href="README.en.md"><img alt="English" src="https://img.shields.io/badge/English-lightgrey?style=flat-square"></a>
  <a href="README.ja.md"><img alt="日本語" src="https://img.shields.io/badge/%E6%97%A5%E6%9C%AC%E8%AA%9E-blue?style=flat-square"></a>
  <a href="README.ko.md"><img alt="한국어" src="https://img.shields.io/badge/%ED%95%9C%EA%B5%AD%EC%96%B4-lightgrey?style=flat-square"></a>
</p>

<p>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Release" src="https://img.shields.io/github/v/release/MWangLF/DJstudio?style=flat-square&label=Release&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/MWangLF/DJstudio/total?style=flat-square&label=Downloads&color=blue"></a>
  <a href="https://github.com/MWangLF/DJstudio"><img alt="Repo" src="https://img.shields.io/badge/GitHub-DJstudio-blue?style=flat-square"></a>
</p>

> **最新バージョン [0.1.3.1](https://github.com/MWangLF/DJstudio/releases/tag/v0.1.3.1)** · [変更履歴](CHANGELOG.md) · [インストールと更新](#インストールと更新) · [不具合報告](https://github.com/MWangLF/DJstudio/issues)

**DJstudio** は FFXIV 向けの Dalamud オーディオプラグインです。簡体字中国語・英語・日本語・韓国語の 4 言語 UI に対応しています（デフォルトでゲーム言語に連動、設定からいつでも即時切替可能）。完全なオーディオコーデックを内蔵（FFmpeg 不要）し、ローカルライブラリ、オンライン検索、NetEase 公開リストのインポート、再生キュー管理、展開式レコード歌詞プレビュー、独立フローティング歌詞、リアルタイム歌詞エディター、Honorific 歌詞称号連携、Penumbra によるアクション／エモート音声置換、Lightless 経由の Pulsar 同期配信に対応します。

## 主な機能

- **ダークパープル 3 ペイン UI ＆ ミニプレーヤー**
  - Brio Dark 基調の 3 ペイン構成（ナビゲーション／コンテンツ／再生キュー）を採用し、再生位置を保ったまま滑らかなフェードアニメーションでミニプレーヤーに折りたためます。
  - 同名画像・埋め込みアートワーク・フォルダジャケット・オンラインジャケットを自動取得。再生中の曲をキュー先頭に固定し、重複登録を自動スキップ、ドラッグ並び替え・ボトムバーへのドロップ即時再生、順番／シャッフル／全曲リピート／1 曲リピートの 4 モードに対応します。
- **レコード歌詞プレビュー・フローティング歌詞・リアルタイム編集**
  - **歌詞プレビュー**：左下のジャケットまたはタイムラインの「詞」ボタンからその場で滑らかに展開。「標準／レコード × アンビエント／全画面カバー」および純粋な「歌詞」の全 5 モード、回転レコードとトーンアーム、ジャケット主色連動の背景演出を備えています。
  - **フローティング歌詞**：常に最前面表示、クリック透過ロック（上部ロック位置付近にカーソルを合わせると解除ボタンがフェード表示、画面端・画面外配置を保持）、ホバーツールバー、システムフォント／サイズ／太さ／縁取り、1 行・2 行表示、横書き・縦書き、配置設定、配色プリセット（標準 DJ パープル）、カラオケ風プログレス色塗りに対応します。
  - **リアルタイム歌詞エディター**：独立サブウィンドウでサイドバーのタイムスタンプと純テキスト歌詞を分離入力でき、下部タイムラインからワンクリックで「打点して次の行へ」が可能。ダウンロード済み歌詞・`DJstudio/Lyrics`・ローカル `.lrc`・プレーンテキストの読み込みと、編集内容の即時同期に対応します。
- **キャラクター音楽タイムライン ＆ Honorific 歌詞称号**
  - 下部タイムラインで自キャラが再生中の Mod 楽曲の進捗と SCD ループ区間をリアルタイム追跡（手動発動アクションにも対応）。
  - [Honorific](https://github.com/Caraxi/Honorific) 連携で曲名や同期歌詞を称号表示可能（単曲紐付け・共通歌詞・同名自動一致に対応、[サンプル LRC](Examples/称号同步示例.lrc) 付属）。DJstudio が置換した自キャラ音声・Pulsar キュー・Beefweb 再生のみに作用します。
- **Penumbra アクション音声置換・プリセット ＆ 一時 Mod 連動**
  - エモート／アクションを検索して既存 `.scd` 音声パスを解析または新規作成し、`.pap` / `.tmb` へ音声イベントを無劣化注入。他 Mod を改変せず、不要になった一時ファイルも自動整理します。
  - アクションプリセット（プリセットごとにアクション・パス・連動 Mod を保存）および Penumbra V5 一時 Mod 連動（有効切替・優先度・単一／複数オプショングループ設定、現在有効な Mod の一括インポート対応；無効化・モード切替・アンロード時に自動復元）に対応します。
  - アンカー置換モードはデフォルトでループ SCD を生成し（再生順と分離、最終曲は次曲追加までループ待機）、適用・再描画・アクション発動を自動実行します。NAudio / NVorbis / Media Foundation デコードおよび純マネージド Ogg Vorbis / MS ADPCM エンコードを内蔵しています。
- **オンライン検索・カスタム音源・ローカル保存**
  - 標準で [GD 音楽台（国際版）](https://music.gdstudio.xyz/) の公開開発者 API を利用（NetEase で HTTP 521～524 発生時は公開バックアップ経路へ自動切替）。NetEase 公開アルバム／プレイリストのインポート（最大 5,000 曲）や、GD 互換・JSON GET カスタム音源の追加にも対応します。
  - `DJstudio` フォルダ配下で再生キャッシュ（`Cache`）、SCD 再利用キャッシュ（`ScdCache`、同一曲・同一設定の再エンコードを省略し同期ハッシュを安定化）、許可済みダウンロード（`Downloads`）、編集済み歌詞（`Lyrics`）を管理します。**GD の公開規約ではダウンロード・再配布・商用利用が禁止されています。保存・キャッシュ・共有は明確に許可されたコンテンツのみで行ってください。**
- **Pulsar 同期配信 ＆ Beefweb 連携**
  - Lightless Sync を通じてペアリング済みかつ同期許可のある Pulsar ユーザーへ音声・曲名・再生進捗を配信（初期状態オフ、ローカルパス非送信、終了時に一時ファイルを自動削除）。
  - ローカルの foobar2000（[Beefweb](https://github.com/hyperblast/beefweb)）の再生連動および操作にも対応（SSE リアルタイム更新対応、認証パスワードはメモリ内のみ保持）。

## 主なコマンド

- `/djstudio`：メインウィンドウを開く／復元
- `/djstudio lyrics`：フローティング歌詞のオン／オフ切替
- `/djstudio lock` / `/djstudio unlock`：フローティング歌詞のロック／解除

## インストールと更新

**Dalamud API 15 / .NET 10** が必要です。アクション置換には [Penumbra](https://github.com/xivdev/Penumbra)、歌詞称号には [Honorific](https://github.com/Caraxi/Honorific)、Pulsar 送信には Lightless が必要です。

### 📦 Dalamud カスタムリポジトリからインストール（推奨）

1. ゲーム内で `/xlsettings` を実行し、**実験的機能（Experimental）** タブを開きます。
2. **カスタムプラグインリポジトリ** に以下の URL を追加し、有効化して保存します：
   ```text
   https://raw.githubusercontent.com/MWangLF/Blackest-Night/main/repo.json
   ```
3. `/xlplugins` を開き、**DJstudio** を検索してインストールまたは更新します。
4. `/djstudio` でメインウィンドウを開きます。

### 🛠️ 手動インストール（開発プラグイン）

1. [Releases](https://github.com/MWangLF/DJstudio/releases) から最新版アーカイブをダウンロードし、すべてのファイルを展開します（同梱の依存 DLL をすべて保持してください）。
2. `/xlsettings` → **実験的機能** → `Dev Plugin Locations` に `DJstudio.dll` のフルパスを追加します。
3. `/xlplugins` → **開発ツール** から DJstudio を有効化します。

## フィードバック・サポート

不具合報告や機能要望は [Issues](https://github.com/MWangLF/DJstudio/issues) までお寄せください。詳細な更新内容は [CHANGELOG.md](CHANGELOG.md) をご覧ください。

## ソースからビルド

.NET 10 SDK と Dalamud（API 15）が必要です：

```bat
dotnet build DJstudio.sln -c Release -p:Platform=x64 -p:DalamudLibPath=%APPDATA%\XIVLauncherCN\addon\Hooks\dev\
```

## 謝辞

- [WayuSama/Pulsar](https://github.com/WayuSama/Pulsar) & [GD 音楽台](https://music.gdstudio.xyz/)：オンライン検索の設計および公開開発者 API
- [Pulsar](https://github.com/Drovolon/Pulsar) / [Lightless](https://git.lightless-sync.org/Lightless-Sync/LightlessClient) / [Beefweb](https://github.com/hyperblast/beefweb)：同期配信および foobar2000 制御連携
- [Aetherphone](https://gitlab.com/aetherphone/ffxiv-aetherphone) / [Honorific](https://github.com/Caraxi/Honorific)：一時曲名・同期歌詞称号連携
- [Penumbra](https://github.com/xivdev/Penumbra) / [Dalamud VFXEditor](https://github.com/0ceal0t/Dalamud-VFXEditor)：Mod IPC・SCD・アクションリソース仕様参照
- [NAudio](https://github.com/naudio/NAudio) / [NVorbis](https://github.com/ioctlLR/NVorbis) / [.NET Ogg Vorbis Encoder](https://github.com/SteveLillis/.NET-Ogg-Vorbis-Encoder) / [Blake3.NET](https://github.com/xoofx/Blake3.NET)：オーディオコーデックおよびハッシュ計算
