# DwmPdf

高精度タッチパッドでPDFラスタライズを題材に最高の操作感で閲覧できるようにする方法を探るためのアプリ。起動すると 12 ページのサンプルPDFを開く。

## 起動

Windows x64、.NET 10 SDK、Windows SDK 10.0.26100（x64 の fxc.exe とヘッダーを含む）、WinApp CLI を使用する。初回は NuGet パッケージの復元と開発用パッケージの登録が必要。リポジトリ直下で実行する。

```powershell
winapp run DwmPdf -c Release --arch x64 --devtools off --detach
```

既定の描画経路は Composition。DXGI スワップチェーン版は次のコマンドで起動する。`UseDxgiSwapChain=true` がプリプロセッサシンボル `DXGI_SWAP_CHAIN` を定義する。

```powershell
winapp run DwmPdf -c Release --arch x64 -p UseDxgiSwapChain=true --devtools off --detach
```

DXGI 版は Win32 のトップレベル HWND のクライアント領域全体を、1 本のスワップチェーンに描画する。高精度タッチパッドのパン、ピンチ、慣性は Direct Manipulation が処理する。ウィンドウスレッドがタイルを公開して `Present` し、ラスタライズは既存のワーカーが行う。[Microsoft の入力 API 解説](https://learn.microsoft.com/windows/win32/input-precisiontouchpad/precision-touchpad-portal)

- `Ctrl+O` で PDF を開く
- `F11` でボーダーレス全画面を切り替え、`Esc` でウィンドウ表示に戻る
- ホイールまたは矢印キーでスクロール、`Ctrl+ホイール` でズーム、`Ctrl+0` で等倍


## 描画の流れ

- Composition 版では WinUI の `ScrollView` が内部の Composition `InteractionTracker` で移動・拡縮する。コンテンツ直下の Grid が変換を受け、その子の Canvas にタイルの Visual を置く。[Microsoft の解説](https://learn.microsoft.com/windows/apps/develop/ui/controls/scroll-controls)
- 表示要求を最新のものに置き換え、ワーカーは低解像度のページ画像、可視タイル、余白の順に描く。先読みは過去のタイル公開時間の p95 と表示範囲の四辺の移動から予測する。詳細タイルは原則 384 px 角で 1 px の重なりを持ち、公開面の予算は 96 MiB。
- 既定の Slug 版は PdfPig でページを解釈し、文字や塗りつぶしの輪郭を GPU 上でラスタライズする。プレビューと詳細タイルは同じ描画命令を使い、詳細タイルでは各軸 2 倍の描画結果を 2×2 平均する。未対応の内容にはプレースホルダーを表示する。[Slug の原論文](https://jcgt.org/published/0006/02/02/)
- Windows 組み込み版に切り替えるには、`DwmPdf/PdfRasterizer.cs` の `using DwmPdf.SlugPdf;` を `using DwmPdf.WindowsPdf;` に変更して再ビルドする。両方の実装が同じページサイズ、切り出し矩形、描画先寸法のインターフェースを使う。
- 操作中は文書に固定した格子と切り上げた描画倍率でタイルを再利用する。先読みまで描き終えれば、操作中でも最新の通知位置に対する正確な倍率と画素格子で可視領域を描き直す。停止後はその格子を最優先にする。[座標系と設計図](doc/algorithm.md)

## コーパスでの描画テスト

`samplePdf/veraPDF-corpus` に veraPDF コーパスを置き、リポジトリ直下で実行する。引数なしでは代表ページのプレビューと部分タイルを Windows の出力と画素比較する。`--all-pages` は全ページのプレビューを Slug 版で描画し、プレースホルダーの件数と描画エラーを集計する。`--compare-passing` では、ファイル名に `-pass-` を含む適合サンプルの描画を Windows 版と比較する。

```powershell
dotnet run --project tests/CorpusRender -c Release -p:Platform=x64
dotnet run --project tests/CorpusRender -c Release -p:Platform=x64 -- --all-pages
dotnet run --project tests/CorpusRender -c Release -p:Platform=x64 -- --compare-passing
```

全件描画テストでは、置き換えた箇所のあるページをファイル名とページ番号で出力する。例えば動的 XFA フォームはページ全体を、外観を再現できない注釈はその矩形を置き換える。画像比較では 4×4 ピクセルの領域ごとにインク量を集計し、参照画像に対する相対差が 35% を超えると失敗として記録する。
