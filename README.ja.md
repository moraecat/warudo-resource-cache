# Warudo Resource List Cache

[한국어](README.md) · [English](README.en.md) · **日本語**

**[最新版をダウンロード · ResourceListCachePlugin.cs](https://github.com/moraecat/warudo-resource-cache/releases/latest/download/ResourceListCachePlugin.cs)** · [0.4.1 の変更点](https://github.com/moraecat/warudo-resource-cache/releases/tag/v0.4.1)

Warudo のソース選択画面で、一覧の再表示を速くし、Steam ワークショップのサムネイルが表示されない問題を改善する Playground プラグインです。プロップ、環境、キャラクター、パーティクルのローカルとワークショップの一覧に対応しています。

## インストールと更新

**Warudo Pro 0.15.4 で動作を確認しました。** `ResourceListMemoryCache` などの内部 API を使用するため、ほかのバージョンではコンパイルや読み込みに失敗する場合があります。

1. シーンを保存し、Warudo を終了します。
2. 上のリンクから `ResourceListCachePlugin.cs` をダウンロードし、Warudo のインストール先にある `Warudo_Data/StreamingAssets/Playground/` に入れます。更新する場合は古いファイルを上書きして、同じプラグインが複数残らないようにしてください。
3. Warudo を起動し、プラグイン一覧に **Resource List Cache** があることを確認します。ログは `Player.log` で `[ResourceListCache]` を検索してください。

削除する場合は Warudo を終了し、スクリプトを取り除いてから再起動します。Playground スクリプトはサンドボックスなしで実行されるため、導入前に[ソースコード](ResourceListCachePlugin.cs)をご確認ください。

## 0.4.1 の変更点

- **一覧** — ファイルの変更に応じて Warudo が更新するメモリ上の一覧を再利用します。ほかのプラグインの専用フォルダーにあるプロップは除外します。一覧の準備中は従来の表示名キャッシュと 3 秒間の一覧キャッシュを使えます。
- **サムネイル** — 対応する `.warudo` ファイルでは、アイコンを含むメタデータだけをバックグラウンドで読み取ります。同じファイルへの同時リクエストはまとめて処理します。Warudo 標準の MOD ローダーが必要な場合は、引き続きメインスレッドで順に処理します。
- **ワークショップ** — ローカルで見つからない場合も、ワークショップの検索を続けます。アイコンがない場合は Steam のプレビュー画像を取得して保存します。初回の取得にはインターネット接続が必要です。同じパック内のプロップには同じ画像が表示されることがあります。アイコンのないローカルファイルはプレビューが空欄になる場合があります。

## キャッシュの管理

保存先は `%USERPROFILE%/AppData/LocalLow/HakuyaLabs/Warudo/` です。初期化する場合は Warudo を終了し、必要な項目だけを削除してください。

- `moraecat_thumbnail_cache/` — ファイルのパス、更新日時、サイズでサムネイルを識別します。メモリの上限は 32 MiB です。起動時に 60 日間未使用のファイルを削除し、ディスク使用量を 300 MiB 以内に整理します。
- `moraecat_resource_name_cache.json` — 一覧を直接検索する際に使う表示名のキャッシュです。

[開発記録とテスト結果（韓国語）](https://moraecat.me/blog/warudo-source-caching/)

---

[moraecat](https://github.com/moraecat) · MIT
