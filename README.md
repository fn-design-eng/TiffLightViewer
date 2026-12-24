# Tiff Light Viewer

Windows向けの軽量TIFFビューアです。

**[最新版をダウンロード（Windows x64 / ZIP）](https://github.com/fn-design-eng/TiffLightViewer/releases/latest)**

リリースページの「Assets」から `TiffLightViewer-v…-win-x64.zip` を選んでください。

## 主な機能

- `.tif` / `.tiff` の表示
- マルチページTIFFのページ移動
- 同一フォルダ内の前後TIFF移動
- 拡大、縮小、実寸、ウィンドウに合わせる、回転表示
- 元ファイルパスを指定したペイント起動
- ウィンドウへのTIFFファイルのドラッグ&ドロップ
- 重いTIFF向けのページ遅延読み込みと前後ページキャッシュ

## 開発

.NET 10 SDK が必要です。

```powershell
dotnet build
dotnet run -- "C:\path\to\sample.tif"
```

## 操作

- マウスホイール: 拡大 / 縮小
- 拡大時の左ドラッグ: 表示位置の移動
- 画像表示エリアでマウスの中ボタンをダブルクリック: 画像全体をウィンドウに合わせる
- `1` キー: 元画像の1画素を画面の1画素で表示（100%）。大きな画像はプレビューを先に表示し、拡大や移動が落ち着いたら表示範囲を詳細表示
- 左右キー: 同じフォルダ内の前後TIFFへ移動
- PageUp / PageDown: マルチページTIFFのページ移動
- 下部中央ツールバー: ズーム、前後ファイル移動、ウィンドウに合わせる、左右回転、ペイント起動
- 複数ページTIFFでは、ツールバーの上にページ番号と前後ページボタンを表示
- 表示テーマ: Windowsのアプリテーマ設定に追従

表示中の元ファイルを上書き保存したり、同じ名前のファイルに置き換えたりすると、変更通知を受けて自動で読み直します。ページ、回転、表示倍率または全体表示を維持し、ページ数が減った場合は最終ページを表示します。

保存中などで読み込めない間は直前の画像を残します。再試行後も反映されない場合や、変更通知が届かない共有フォルダでは、保存完了後にファイルを開き直してください。

## 公開版の使い方

1. Windows x64 に [.NET Desktop Runtime 10 (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) をインストールします。
2. 公開ZIPを展開し、中の `TiffLightViewer` フォルダで PowerShell から `.\Install-TiffDecoder.ps1` を一度実行します。デコーダーは NuGet.org から取得し、配布時のハッシュと照合します。この手順にはインターネット接続が必要です。
3. 同じフォルダの `TiffLightViewer.exe` を起動します。

アプリのバージョンは画面の右下、またはEXEのプロパティの「詳細」から確認できます。

スクリプトの実行が既定で無効な場合は、配布元を確認したうえで、組織のポリシーで許可されていれば次の手順を使えます。管理者権限は不要で、実行ポリシーの指定は起動したプロセス限りです。

```powershell
Unblock-File -LiteralPath .\Install-TiffDecoder.ps1
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Install-TiffDecoder.ps1
```

更新時はアプリを終了し、新しいZIP内の `TiffLightViewer` フォルダを、既存の同名フォルダがある場所へコピーして上書きします。デコーダーが更新されたリリースでは、上書き後に `.\Install-TiffDecoder.ps1` を再実行してください。

## 公開版の作成

リリース時は `TiffLightViewer.csproj` の `Version` を更新します。リポジトリ直下から PowerShell 7 で `.\scripts\New-PublicRelease.ps1` を実行すると、`dist/TiffLightViewer-v1.0.0-win-x64.zip` のように、バージョンを含む公開用ZIPが作られます。アプリのライセンスは [MIT](LICENSE)、第三者コンポーネントは [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) を参照してください。

上書き更新のため、ZIP内のフォルダ名 `TiffLightViewer` と実行ファイル名 `TiffLightViewer.exe` はバージョンが変わっても固定です。

### 公開前の検査

作成側ではPowerShell 7、Git、Python 3.11以降と、リポジトリ外の `%LOCALAPPDATA%\TiffLightViewer\release-privacy.json` を使います。設定には承認済みの匿名メール、照合語、旧SHA一覧、確認済みの.NET第三者告知のSHA-256を保管します。設定や検査に問題がある場合、ZIPの作成を中止します。同じ版のZIPを意図的に置き換える場合だけ `-ReplaceExisting` を指定してください。

リポジトリ直下で、作業段階に応じて次のコマンドを実行します。公開前の例では、タグ名、ZIP、Release説明文を実際の公開対象に合わせてください。

```powershell
# コミット・タグ作成前
python -B -E .\scripts\check_release.py --identity-only

# push前
python -B -E .\scripts\check_release.py --ref refs/heads/main

# Release公開前
python -B -E .\scripts\check_release.py --ref refs/heads/main --ref refs/tags/v1.0.1 --zip .\dist\TiffLightViewer-v1.0.1-win-x64.zip --notes ..\release-notes.md
```

`--ref` は公開するブランチやタグごとに指定します。省略時はローカルの全ブランチ・タグとHEADを検査します。終了コードが0のときだけ次へ進み、公開直前にZIPのSHA-256を検査結果と照合します。画像の写り込みは目視で確認してください。検査後に公開内容を変更した場合は再検査します。

## ローカル利用向けの発行

次の出力には外部ライブラリが同梱されます。公開ZIPの代わりには使用しないでください。

```powershell
dotnet publish -p:PublishProfile=SelfContained
dotnet publish -p:PublishProfile=FrameworkDependent
```

- .NET内包版: `bin\Release\net10.0-windows\win-x64\publish-self-contained\`
- .NET Desktop Runtime 10 必須版: `bin\Release\net10.0-windows\win-x64\publish-framework-dependent\`
