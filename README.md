# 🌿 DiskinfoGarden

[日本語](#日本語) | [English](#english)

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)
[![Platform: Windows x64](https://img.shields.io/badge/Platform-Windows%20x64-0078D6.svg)](#動作環境)
[![Runtime: .NET 11 Desktop Runtime](https://img.shields.io/badge/.NET-11%20Desktop%20Runtime-512BD4.svg)](#動作環境)
[![Release: 0.1.1](https://img.shields.io/badge/Release-0.1.1-2E7D32.svg)](https://github.com/ruminar/DiskinfoGarden/releases/latest)

---

## 日本語

**DiskinfoGarden** は、ローカル SSD / HDD およびネットワーク共有（SMB / UNC）に対応した、高速かつ安全重視の Windows x64 向け **ディスク使用量分析＆重複ファイル検出ユーティリティ**（**.NET 11 / WPF**）です。

常駐サービスや外部データベースを使わない軽快なフレームワーク依存型ポータブル構成で、ストレージの物理特性（SSD / HDD / SMB）に合わせた並列 I/O 制御、しきい値に応じた完全／簡易チェック＆破損疑い検知・ZIP 整合性検査、ダークモード・システム連動、10ヶ国語対応、GitHub Releases 連携の自動アップデートを備えています。

### 主な機能

1. **高速ディスク使用量分析**
   - **適応型並列スキャン（Adaptive Concurrency）**：Win32 API（`IOCTL_STORAGE_QUERY_PROPERTY` / `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`）により SSD / HDD / SMB を自動判別し、物理ディスク単位のセマフォで最適な並列度・バッファサイズを制御します。
   - **高速ファイル列挙**：`FileSystemEnumerable<T>` による非再帰並列走査、長パス（`\\?\` / `\\?\UNC\`）対応、シンボリックリンク・ジャンクションの無限ループ回避、SMB ネットワークエラー時のリトライおよび安全中断に対応します。
   - **統合ターゲットドロップダウン**：自動検出ドライブ（空き容量バー・種別バッジ付き）と保存済みパス（UNC 共有・任意フォルダ、アプリ終了後も永続化・個別 `×` 削除可能）を 1 本の編集可能ドロップダウンで切り替えられます。
   - **直感的な容量可視化**：
     - 左ペインの仮想化フォルダ階層ツリー（全体占有率バー・**直下ファイル／サブフォルダの 2 色色分けモード**・親占有率・ファイル数）。
     - 右ペインの詳細一覧（数値・日時ソート対応、**フォルダ内最大項目＝100% 基準バー切替**）。
   - **所要時間ベースのスキャンキャッシュ**：スキャン所要時間が設定しきい値（既定 20 秒）を超えた結果のみメモリに保持し、ドライブ切替時に即座に復元します（アプリ終了時に破棄・一括解放可能・キャンセル結果は非キャッシュ）。
2. **多段階フィルタリング＆大容量高速比較による重複ファイル検出**
   - **完全チェック／簡易チェック自動分岐**：ファイルサイズ上限（既定 `20 MiB`、無制限指定も可）以下のファイルは 4KB 部分ハッシュ（`XxHash128`）→ フル `SHA-256` で完全一致を確定。上限超の大容量ファイルは先頭・末尾を含む等間隔 10 区間（既定 `64 KiB × 10 区間 ＝ 最大 640 KiB`）の多点分散サンプリング比較により、非ゼロ不一致を即時打ち切りしつつ「推定一致」と全バイトゼロ区間による **「破損疑い」** を分類します。
   - **選択グループ完全チェック＆ZIP整合性検査**：簡易チェックの候補グループだけを対象にオンデマンドでフル `SHA-256` 検証を実行可能。また、**.NET 11 標準 `ZipArchive` の CRC-32 自動検証**により、ZIP ファイルの破損有無をディスク展開なしで安全に検査できます（暗号化・未対応圧縮・分割 ZIP は `検査不可` として破損誤検知を防止）。
   - **ハードリンク＆クラウド未実体ファイル保護**：NTFS ハードリンク同一実体照合（`GetFileInformationByHandle`）により容量の二重計上を防止。OneDrive 等のオンデマンドファイルは既定で除外します。
   - **便利な整理操作**：ダブルクリックによる関連付けアプリ起動（実行ファイル／スクリプトは確認ダイアログ付き）、完全一致グループ限定の一括選択補助、上下／左右分割切替、BOM 付き UTF-8 CSV 出力に対応します。
3. **安全第一（Read-Only by Default）**
   - スキャン・ハッシュ計算・ZIP 検査はすべて非破壊の読み取り専用（`FileShare.ReadWrite | FileShare.Delete`）で実行します。
   - ローカルファイルの削除は **Windows ゴミ箱移動（`IFileOperation` + `FOFX_RECYCLEONDELETE`）** を基本とし、ゴミ箱上限超過・非対応ドライブ・ネットワーク共有（UNC）の場合も勝手に完全削除へフォールバックせず、**明示的な同意チェック付きの完全削除確認**を経た場合のみ実行します。
   - グループ全選択や未確定（簡易チェック）保持に対する警告表示、および削除直前の **TOCTOU 再検証（サイズ・更新日時・File ID 一致確認）** を実装しています。
4. **快適なデスクトップ体験・多言語・自動アップデート**
   - **テーマ切替**：ライト／ダーク／Windows システム連動（タイトルバーの DWM ダークモード同期対応）。
   - **10ヶ国語対応（ライブ切替）**：日本語・English・简体中文・繁體中文・한국어・Deutsch・Français・Español・Português (Brasil)・Русский（既定は OS 言語自動連動、再起動不要）。
   - **自動アップデート**：GitHub Releases から最新版を確認し、SHA-256 検証・ZIP 安全展開のうえ自動で適用・再起動します。
   - **カスタムアイコン維持**：実行ファイルと同階層の `app.ico` を差し替えてカスタマイズでき、自動アップデート後も保持されます。

### 動作環境

- **OS**: Windows 10 / Windows 11 (x64)
- **実行権限**: 通常ユーザー権限（管理者権限不要）
- **.NET ランタイム**: **[.NET 11 Windows Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/11.0)**（Framework-dependent 方式のため、配布 ZIP に .NET ランタイムは同梱しません）

### クイックスタート

1. 未導入の場合は **[.NET 11 Windows Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/11.0)** をインストールします。
2. [GitHub Releases](https://github.com/ruminar/DiskinfoGarden/releases/latest) から最新の `DiskinfoGarden-<version>-win-x64-portable.zip` をダウンロードします。
3. 任意のフォルダへ展開し、トップフォルダ直下の **`DiskinfoGarden.exe`** を起動します（`app/versions/<version>/DiskinfoGarden.App.exe` は直接起動しないでください）。

### ポータブルディレクトリ構成

```text
<展開先フォルダ>/
├── DiskinfoGarden.exe             # 起動窓口（ランチャー / ランタイム非同梱）
├── app.ico                        # アプリアイコン（ユーザー差し替え可能・自動更新で上書きしない）
├── LICENSE
├── README.md
└── app/
    └── versions/
        └── <version>/             # WPFアプリ本体・依存DLL・設定JSON
            ├── DiskinfoGarden.App.exe
            ├── DiskinfoGarden.App.dll
            ├── DiskinfoGarden.Core.dll
            └── ...
```

設定ファイルとログは以下の場所へ保存されます：
- 設定: `%LocalAppData%\DiskinfoGarden\settings.json`
- ログ: `%LocalAppData%\DiskinfoGarden\logs\app-YYYYMMDD.log`（直近 7 世代自動ローテーション）

### ソースからのビルド・テスト

**.NET 11 SDK** がインストールされた Windows 環境で実行できます。

```powershell
# テスト実行・Releaseビルド・フレームワーク依存型ポータブル版生成・dist/ へのZIP＆SHA-256出力を一括実行
.\build.ps1

# 自己完結型（ランタイム同梱）でビルドしたい場合
.\build.ps1 -SelfContained

# 開発ビルド＆起動
dotnet run --project src/DiskinfoGarden.App/DiskinfoGarden.App.csproj

# ユニットテスト・結合テスト実行
dotnet test tests/DiskinfoGarden.Tests/DiskinfoGarden.Tests.csproj -c Release

# ベンチマーク実行（BenchmarkDotNet）
dotnet run -c Release --project benchmarks/DiskinfoGarden.Benchmarks/DiskinfoGarden.Benchmarks.csproj
```

設計仕様の詳細は [spec/design.md](spec/design.md) および [spec/diskinfogarden_undup_design.md](spec/diskinfogarden_undup_design.md) を参照してください。

---

## English

**DiskinfoGarden** is a fast, safety-first **disk usage analyzer and duplicate file finder** for Windows x64 built with **.NET 11 / WPF**. Distributed as a lightweight framework-dependent portable utility with no background service or external database, it adapts its I/O concurrency to local SSDs, local HDDs, and SMB/UNC network shares.

### Key Features

- **Adaptive Disk Usage Analysis**
  - Detects storage characteristics (`Local SSD`, `Local HDD`, `Network SMB`, `Removable`) via Win32 `DeviceIoControl` and throttles concurrency per physical disk or share.
  - Non-recursive parallel traversal powered by `FileSystemEnumerable<T>` with long-path (`\\?\` / `\\?\UNC\`) support, reparse-point loop protection, and SMB transient retry / safe abort.
  - Unified editable target dropdown combining auto-detected drives (with free-space bars) and persistent saved paths (UNC shares & folders with inline `×` removal).
  - Virtualized folder tree with **Direct vs. Subdirectory two-tone share bar toggle**, right-pane detail view with **Scale-to-Max bar toggle**, numeric sorting, and **duration-based in-memory scan caching** (default > 20s, cleared on exit).
- **Multi-Stage & Large-File Duplicate Finder**
  - Automatic **Full Check / Quick Check** branching by configurable file-size threshold (default `20 MiB`, or Unlimited): full `SHA-256` verification for smaller files, and fast 10-point distributed sampling (default `64 KiB × 10 = 640 KiB`, always including head & tail) with immediate pruning on non-zero mismatch and **Probable Match / Suspected Corrupt (all-zero segment)** classification for larger files.
  - On-demand **Full Check** for any selected Quick Check group and stream-based **ZIP integrity verification** powered by **.NET 11 automatic CRC-32 verification** (accurately distinguishing encrypted/unsupported/split ZIPs as `Cannot Inspect`).
  - NTFS hard-link physical identity check (`GetFileInformationByHandle`), cloud-placeholder exclusion (e.g., OneDrive Files On-Demand), double-click to open (with executable confirmation), switchable split layout, and UTF-8 with BOM CSV export.
- **Safety-First by Design**
  - Strictly read-only scanning, hashing, and ZIP inspection (`FileShare.ReadWrite | FileShare.Delete`).
  - Local files move to the **Windows Recycle Bin** (`IFileOperation` with `FOFX_RECYCLEONDELETE`) and never silently fall back to permanent deletion; permanent deletion (UNC shares or Recycle Bin overflow/disabled drives) always requires explicit user confirmation.
  - Clear warnings for full-group or unverified Quick Check deletions, plus **TOCTOU re-validation** (size, timestamp, and File ID) right before deletion.
- **Modern Desktop UX**
  - **Light / Dark / System-synced themes** (including dark DWM title bar).
  - **10 UI languages** with OS auto-detection and live switching without restart (`ja`, `en`, `zh-CN`, `zh-TW`, `ko`, `de`, `fr`, `es`, `pt-BR`, `ru`).
  - **Auto-update via GitHub Releases** with SHA-256 verification and user-custom `app.ico` preservation.

### Requirements

- **OS**: Windows 10 / Windows 11 (x64)
- **Runtime**: **[.NET 11 Windows Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/11.0)** (Framework-dependent distribution; the .NET runtime is not bundled in the ZIP)

### Quick Start

1. Install **[.NET 11 Windows Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/11.0)** if not already installed.
2. Download `DiskinfoGarden-<version>-win-x64-portable.zip` from [GitHub Releases](https://github.com/ruminar/DiskinfoGarden/releases/latest).
3. Extract to any folder and run **`DiskinfoGarden.exe`** in the top folder.

### Build & Test from Source

Requires **.NET 11 SDK** on Windows.

```powershell
# Run tests, Release build, framework-dependent portable publish, and ZIP + SHA-256 packaging into dist/
.\build.ps1

# Optional: build a self-contained portable package (bundles .NET 11 runtime)
.\build.ps1 -SelfContained

# Run directly
dotnet run --project src/DiskinfoGarden.App/DiskinfoGarden.App.csproj

# Run tests
dotnet test tests/DiskinfoGarden.Tests/DiskinfoGarden.Tests.csproj -c Release
```

### License

Licensed under the [GNU General Public License v3.0](LICENSE).
