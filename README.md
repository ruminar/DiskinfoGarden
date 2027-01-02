# 🌿 DiskinfoGarden

[日本語](#日本語) | [English](#english)

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)
[![Platform: Windows x64](https://img.shields.io/badge/Platform-Windows%20x64-0078D6.svg)](#動作環境)
[![Runtime: .NET 10 / WPF](https://img.shields.io/badge/.NET-10%20%2F%20WPF-512BD4.svg)](#動作環境)
[![Release: 0.1.0](https://img.shields.io/badge/Release-0.1.0-2E7D32.svg)](https://github.com/ruminar/DiskinfoGarden/releases/latest)

---

## 日本語

**DiskinfoGarden** は、ローカル SSD / HDD およびネットワーク共有（SMB / UNC）に対応した、高速かつ安全重視の Windows x64 向け **ディスク使用量分析＆重複ファイル検出ユーティリティ**（**.NET 10 / WPF**）です。

常駐サービスや外部データベースを使わない軽快なポータブル構成で、ストレージの物理特性（SSD / HDD / SMB）に合わせた並列 I/O 制御、多段階ハッシュによる高速な重複検出、誤削除を構造的に防ぐゴミ箱限定設計、ダークモード・システム連動、10ヶ国語対応、GitHub Releases 連携の自動アップデートを備えています。

### 主な機能

1. **高速ディスク使用量分析**
   - **適応型並列スキャン（Adaptive Concurrency）**：Win32 API（`IOCTL_STORAGE_QUERY_PROPERTY` / `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`）により SSD / HDD / SMB を自動判別し、物理ディスク単位のセマフォで最適な並列度・バッファサイズを制御します。
   - **高速ファイル列挙**：`FileSystemEnumerable<T>` による非再帰並列走査、長パス（`\\?\` / `\\?\UNC\`）対応、シンボリックリンク・ジャンクションの無限ループ回避、SMB ネットワークエラー時のリトライおよび安全中断に対応します。
   - **統合ターゲットドロップダウン**：自動検出ドライブ（空き容量バー・種別バッジ付き）と保存済みパス（UNC 共有・任意フォルダ、アプリ終了後も永続化・個別 `×` 削除可能）を 1 本の編集可能ドロップダウンで切り替えられます。
   - **直感的な容量可視化**：
     - 左ペインの仮想化フォルダ階層ツリー（全体占有率バー・**直下ファイル／サブフォルダの 2 色色分けモード**・親占有率・ファイル数）。
     - 右ペインの詳細一覧（数値・日時ソート対応、**フォルダ内最大項目＝100% 基準バー切替**）。
   - **所要時間ベースのスキャンキャッシュ**：スキャン所要時間が設定しきい値（既定 20 秒）を超えた結果のみメモリに保持し、ドライブ切替時に即座に復元します（アプリ終了時に破棄・一括解放可能・キャンセル結果は非キャッシュ）。
2. **多段階フィルタリングによる重複ファイル検出**
   - **Stage 0〜4 パイプライン**：親子パス包含の自動整理 → サイズ選別（実ファイル読込ゼロ） → 先頭 4KB ＋ 末尾 4KB の `XxHash128` 部分ハッシュ → `SHA-256` フルハッシュ確定 → NTFS ハードリンク同一実体照合（`GetFileInformationByHandle`）。
   - **クラウド未実体ファイル保護**：OneDrive 等のオンデマンドファイルを既定で除外し、意図しない大量ダウンロードを防ぎます。
   - **一括選択補助＆エクスポート**：古いファイルの自動選択、指定フォルダ配下の一括選択、上下／左右分割切替、BOM 付き UTF-8 CSV 出力に対応します。
3. **安全第一（Read-Only by Default）**
   - スキャン・ハッシュ計算はすべて非破壊の読み取り専用（`FileShare.ReadWrite | FileShare.Delete`）で実行します。
   - アプリ内からの削除は **ローカルドライブの Windows ゴミ箱移動（`IFileOperation` + `FOFX_RECYCLEONDELETE`）のみ** に限定し、完全削除へのフォールバックを禁止しています。
   - ネットワーク共有（UNC / マップドドライブ）上のファイルはアプリからの削除を無効化しています。
   - 各重複グループで **最低 1 つの物理実体が必ず未選択で残る強制ガード** と、移動直前の **TOCTOU 再検証（サイズ・更新日時一致確認）** を実装しています。
4. **快適なデスクトップ体験・多言語・自動アップデート**
   - **テーマ切替**：ライト／ダーク／Windows システム連動（タイトルバーの DWM ダークモード同期対応）。
   - **10ヶ国語対応（ライブ切替）**：日本語・English・简体中文・繁體中文・한국어・Deutsch・Français・Español・Português (Brasil)・Русский（既定は OS 言語自動連動、再起動不要）。
   - **自動アップデート**：GitHub Releases から最新版を確認し、SHA-256 検証・ZIP 安全展開のうえ自動で適用・再起動します。
   - **カスタムアイコン維持**：実行ファイルと同階層の `app.ico` を差し替えてカスタマイズでき、自動アップデート後も保持されます。

### 動作環境

- **OS**: Windows 10 / Windows 11 (x64)
- **実行権限**: 通常ユーザー権限（管理者権限不要）
- **ランタイム**: ポータブル配布版（`*-win-x64-portable.zip`）は自己完結型のため **.NET ランタイムの事前インストール不要** です。

### クイックスタート

1. [GitHub Releases](https://github.com/ruminar/DiskinfoGarden/releases/latest) から `DiskinfoGarden-0.1.0-win-x64-portable.zip` をダウンロードします。
2. 任意のフォルダへ展開し、`DiskinfoGarden.App.exe` を起動します。

設定ファイルとログは以下の場所へ保存されます：
- 設定: `%LocalAppData%\DiskinfoGarden\settings.json`
- ログ: `%LocalAppData%\DiskinfoGarden\logs\app-YYYYMMDD.log`（直近 7 世代自動ローテーション）

### ソースからのビルド・テスト

**.NET 10 SDK**（またはそれ以降）がインストールされた Windows 環境で実行できます。

```powershell
# テスト実行・Releaseビルド・ポータブル版生成・dist/ へのZIP＆SHA-256出力を一括実行
.\build.ps1

# 開発ビルド＆起動
dotnet run --project src/DiskinfoGarden.App/DiskinfoGarden.App.csproj

# ユニットテスト・結合テスト実行
dotnet test tests/DiskinfoGarden.Tests/DiskinfoGarden.Tests.csproj -c Release

# ベンチマーク実行（BenchmarkDotNet）
dotnet run -c Release --project benchmarks/DiskinfoGarden.Benchmarks/DiskinfoGarden.Benchmarks.csproj
```

設計仕様の詳細は [spec/design.md](spec/design.md) を参照してください。

---

## English

**DiskinfoGarden** is a fast, safety-first **disk usage analyzer and duplicate file finder** for Windows x64 built with **.NET 10 / WPF**. Designed as a lightweight portable utility with no background service or external database, it adapts its I/O concurrency to local SSDs, local HDDs, and SMB/UNC network shares.

### Key Features

- **Adaptive Disk Usage Analysis**
  - Detects storage characteristics (`Local SSD`, `Local HDD`, `Network SMB`, `Removable`) via Win32 `DeviceIoControl` and throttles concurrency per physical disk or share.
  - Non-recursive parallel traversal powered by `FileSystemEnumerable<T>` with long-path (`\\?\` / `\\?\UNC\`) support, reparse-point loop protection, and SMB transient retry / safe abort.
  - Unified editable target dropdown combining auto-detected drives (with free-space bars) and persistent saved paths (UNC shares & folders with inline `×` removal).
  - Virtualized folder tree with **Direct vs. Subdirectory two-tone share bar toggle**, right-pane detail view with **Scale-to-Max bar toggle**, numeric sorting, and **duration-based in-memory scan caching** (default > 20s, cleared on exit).
- **Multi-Stage Duplicate File Finder**
  - 4-stage pipeline: target path containment deduplication → file-size grouping → head 4KB + tail 4KB `XxHash128` partial hashing → full `SHA-256` verification → NTFS hard-link physical identity check (`GetFileInformationByHandle`).
  - Excludes cloud-only placeholders (e.g., OneDrive Files On-Demand) by default to prevent accidental downloads.
  - Bulk selection helpers, switchable vertical/horizontal split, and UTF-8 with BOM CSV export.
- **Safety-First by Design**
  - Strictly read-only scanning (`FileShare.ReadWrite | FileShare.Delete`).
  - Local files are moved **exclusively to the Windows Recycle Bin** (`IFileOperation` with `FOFX_RECYCLEONDELETE`, never falling back to permanent deletion); deletions on UNC / mapped network drives are blocked.
  - Enforces a **minimum 1 physical copy preserved** invariant per duplicate group plus **TOCTOU re-validation** (file size & timestamp) immediately prior to recycling.
- **Modern Desktop UX**
  - **Light / Dark / System-synced themes** (including dark DWM title bar).
  - **10 UI languages** with OS auto-detection and live switching without restart (`ja`, `en`, `zh-CN`, `zh-TW`, `ko`, `de`, `fr`, `es`, `pt-BR`, `ru`).
  - **Auto-update via GitHub Releases** with SHA-256 verification and user-custom `app.ico` preservation.

### Quick Start

1. Download `DiskinfoGarden-0.1.0-win-x64-portable.zip` from [GitHub Releases](https://github.com/ruminar/DiskinfoGarden/releases/latest).
2. Extract to any folder and run `DiskinfoGarden.App.exe` (self-contained; no separate .NET runtime required).

### Build & Test from Source

```powershell
# Run tests, Release build, self-contained portable publish, and ZIP + SHA-256 packaging into dist/
.\build.ps1

# Run directly
dotnet run --project src/DiskinfoGarden.App/DiskinfoGarden.App.csproj

# Run tests
dotnet test tests/DiskinfoGarden.Tests/DiskinfoGarden.Tests.csproj -c Release
```

### License

Licensed under the [GNU General Public License v3.0](LICENSE).
