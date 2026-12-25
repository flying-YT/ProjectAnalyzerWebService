using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using ProjectAnalyzer.Core;
using ProjectAnalyzer.Core.Models;
using ProjectAnalyzer.Core.Utils;

var builder = WebApplication.CreateBuilder(args);

// 上限値は appsettings.json の "AnalysisLimits" セクションから読み込む。
// デプロイ先では appsettings.json の書き換え、または環境変数（例: AnalysisLimits__MaxConcurrentAnalyses=4）で変更できる。
var limits = builder.Configuration.GetSection(AnalysisLimits.SectionName).Get<AnalysisLimits>() ?? new AnalysisLimits();
limits.Validate();

var maxUploadBytes = limits.MaxUploadSizeMb * 1024L * 1024;
var maxExtractedBytes = limits.MaxExtractedSizeMb * 1024L * 1024;
var minFreeDiskSpaceBytes = limits.MinFreeDiskSpaceMb * 1024L * 1024;

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxUploadBytes;
    // サーバー製品名を応答ヘッダーで明かさない
    options.AddServerHeader = false;
});

var app = builder.Build();

// 出力Markdown 1ファイルあたりの分割しきい値（MB）の許容範囲。
// 画面側の input[min/max] と同じ値に揃えること。
const double MinOutputSizeMb = 0.5;
const double MaxOutputSizeMb = 50.0;

// 解析APIの呼び出しに必須とするヘッダー。
// 独自ヘッダー付きのクロスオリジン要求はブラウザがプリフライトを行い、本アプリはCORSを許可していないため、
// 外部サイトが利用者のブラウザ経由で解析を投げる（CSRF的な悪用で解析枠を占有する）ことを防げる。
const string RequiredRequestHeader = "X-Requested-With";

// 一時領域に作る作業フォルダ・結果ZIPの名前の接頭辞（起動時・定期の掃除対象の判定に使う）
const string WorkDirPrefix = "projectanalyzer-work-";
const string ResultFilePrefix = "projectanalyzer-result-";
// この時間より古い作業フォルダ・結果ZIPは、異常終了などで取り残されたものとみなして削除する
var staleTempEntryAge = TimeSpan.FromHours(1);

// multipart の受信時に受け付けるパート数・テキスト項目の長さの上限
const int MaxFormSections = 32;
const int MaxFormFieldLength = 256;

// 同時に実行できる解析の数。解析（Core の Analyze）は途中で中断できないため、
// リクエスト単位ではなく「解析が実際に終わるまで」枠を占有する。
var analysisSlots = new SemaphoreSlim(limits.MaxConcurrentAnalyses, limits.MaxConcurrentAnalyses);

// セキュリティ関連の応答ヘッダーを全応答（静的ファイルを含む）に付与する。
// 画面のCSS/JSは外部ファイル化しているため、CSPはインラインを許可せず 'self' のみとする。
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers.ContentSecurityPolicy =
        "default-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    await next();
});

// リクエストボディの上限をリクエスト単位で明示的に引き上げる。
// IISインプロセスホスティングではKestrelのMaxRequestBodySize設定は無視され、
// 既定の約28.6MB(30,000,000バイト)を超えるとサーバー層でHTTP 413が返る。
// このFeatureはKestrel・IIS(インプロセス)双方が実装しており、ボディ読み取り前に
// 設定することで両環境で上限を統一できる（[RequestSizeLimit]と同じ仕組み）。
// なおIIS自体のリクエストフィルタリング上限(maxAllowedContentLength)はweb.config側で別途設定する。
app.Use(async (context, next) =>
{
    var maxBodySizeFeature = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (maxBodySizeFeature is { IsReadOnly: false })
    {
        maxBodySizeFeature.MaxRequestBodySize = maxUploadBytes;
    }
    await next();
});

// .NET環境でShift_JISなどのエンコーディングを使用できるようにプロバイダーを登録
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

// ZIPエントリ名のデコードに使うエンコーディング（プロバイダー登録後に取得）
var shiftJisEncoding = Encoding.GetEncoding("Shift_JIS");
var strictUtf8Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

// ZIPエントリ名のエンコーディングを判定してデコードする。
// Windowsエクスプローラ製ZIPはShift_JIS、macOS Finder製ZIPはUTF-8でファイル名を格納し、
// どちらも言語エンコーディングフラグを立てないため、固定エンコーディングでは両環境を両立できない。
// アーカイブをLatin1で開いて生バイトを保持し、UTF-8として妥当ならUTF-8、不正ならShift_JISとみなす。
string DecodeZipEntryName(string rawName)
{
    // 0xFFを超える文字が含まれる場合は、.NETが言語エンコーディングフラグを見てUTF-8で
    // デコード済み（=Latin1の生バイトではない）ため、そのまま使用する。
    foreach (var ch in rawName)
    {
        if (ch > 0xFF) return rawName;
    }

    var rawBytes = Encoding.Latin1.GetBytes(rawName);
    try
    {
        return strictUtf8Encoding.GetString(rawBytes);
    }
    catch (DecoderFallbackException)
    {
        return shiftJisEncoding.GetString(rawBytes);
    }
}

// 異常終了などで取り残された作業フォルダ・結果ZIPを削除する。
// 同じ一時領域を別プロセス（IISのオーバーラップリサイクル等）が使っている可能性があるため、
// 一定時間以上更新されていないものだけを対象にする。
void SweepStaleTempEntries()
{
    var tempRoot = Path.GetTempPath();
    var threshold = DateTime.UtcNow - staleTempEntryAge;
    try
    {
        foreach (var dir in Directory.EnumerateDirectories(tempRoot, WorkDirPrefix + "*"))
        {
            if (Directory.GetLastWriteTimeUtc(dir) < threshold)
            {
                TryDeleteDirectory(dir);
            }
        }

        foreach (var file in Directory.EnumerateFiles(tempRoot, ResultFilePrefix + "*.zip"))
        {
            if (File.GetLastWriteTimeUtc(file) < threshold)
            {
                try { File.Delete(file); }
                catch (Exception ex) { app.Logger.LogWarning(ex, "取り残された結果ZIPを削除できませんでした: {Path}", file); }
            }
        }
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "一時領域の掃除に失敗しました。");
    }
}

// 作業フォルダを削除する。失敗しても応答を壊さないよう、例外はログに記録するだけにする。
void TryDeleteDirectory(string? path)
{
    if (path is null) return;
    try
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "作業フォルダを削除できませんでした: {Path}", path);
    }
}

// 一時領域の空き容量が下限を下回っていないか確認する。取得できない環境では確認を省略する。
bool HasEnoughFreeDiskSpace()
{
    if (minFreeDiskSpaceBytes <= 0) return true;
    try
    {
        var available = new DriveInfo(Path.GetTempPath()).AvailableFreeSpace;
        if (available >= minFreeDiskSpaceBytes) return true;

        app.Logger.LogWarning("一時領域の空き容量が不足しているため解析を受け付けません。空き: {Available} バイト / 下限: {Required} バイト",
            available, minFreeDiskSpaceBytes);
        return false;
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "一時領域の空き容量を取得できなかったため、確認を省略します。");
        return true;
    }
}

// 起動時と、その後1時間ごとに一時領域を掃除する
SweepStaleTempEntries();
_ = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
    try
    {
        while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
        {
            SweepStaleTempEntries();
        }
    }
    catch (OperationCanceledException)
    {
        // アプリ終了時
    }
});

// 静的ファイル（HTMLなど）を配信できるようにする（wwwrootフォルダ用）
app.UseStaticFiles();

// 画面に表示する上限値を返す（appsettings.json で変更された値を画面へ反映するため）
app.MapGet("/api/limits", () => Results.Ok(new
{
    maxUploadSizeMb = limits.MaxUploadSizeMb,
    maxExtractedSizeMb = limits.MaxExtractedSizeMb,
    maxEntryCount = limits.MaxEntryCount,
    minOutputSizeMb = MinOutputSizeMb,
    maxOutputSizeMb = MaxOutputSizeMb,
}));

// ZIPアップロードと分析処理のAPIエンドポイント
app.MapPost("/api/analyze", async (HttpContext context, ILogger<Program> logger) =>
{
    var cancellationToken = context.RequestAborted;

    // --- 本文を読む前に行う確認（拒否する場合にアップロードを受信しきらないようにする） ---

    if (string.IsNullOrEmpty(context.Request.Headers[RequiredRequestHeader]))
    {
        return Error(StatusCodes.Status403Forbidden, $"{RequiredRequestHeader} ヘッダーを付けて送信してください。");
    }

    if (!HasEnoughFreeDiskSpace())
    {
        context.Response.Headers.RetryAfter = "600";
        return Error(StatusCodes.Status503ServiceUnavailable, "サーバーの空き容量が不足しているため、現在解析を受け付けられません。時間をおいて再度お試しください。");
    }

    if (!analysisSlots.Wait(0))
    {
        context.Response.Headers.RetryAfter = "60";
        return Error(StatusCodes.Status503ServiceUnavailable, "現在ほかの解析が実行中のため受け付けられません。しばらく待ってから再度お試しください。");
    }

    DirectoryInfo? workDir = null;
    FileStream? resultStream = null;
    try
    {
        // 作業用の一時ディレクトリを作成する。
        // CreateTempSubdirectory はUnix系では所有者のみアクセス可(0700)で作成するため、
        // 同じサーバーの他ユーザーからアップロード内容を読まれない。
        workDir = Directory.CreateTempSubdirectory(WorkDirPrefix);
        var uploadZipPath = Path.Combine(workDir.FullName, "uploaded.zip");
        var extractTargetDir = Path.Combine(workDir.FullName, "source");
        var outputDir = Path.Combine(workDir.FullName, "output");
        Directory.CreateDirectory(extractTargetDir);
        Directory.CreateDirectory(outputDir);

        // 1. アップロードを受信し、ZIPを作業フォルダへ直接保存する。
        //    IFormFile へのバインドを使うと、ASP.NET Core がOSの一時領域へ別途バッファリングするため
        //    （ディスク使用量が2倍になり、ファイルの権限も既定のまま）、multipart を自前で読み取る。
        var form = await ReadUploadFormAsync(context.Request, uploadZipPath, cancellationToken);
        if (form.Error is not null)
        {
            return Error(StatusCodes.Status400BadRequest, form.Error);
        }

        if (!TryGetBool(form.Fields, "omitCodeBlockTicks", out var omitCodeBlockTicks)
            || !TryGetBool(form.Fields, "outputPerFile", out var outputPerFile)
            || !TryGetBool(form.Fields, "sanitizeHtmlTags", out var sanitizeHtmlTags)
            || !TryGetBool(form.Fields, "removeIndent", out var removeIndent)
            || !TryGetBool(form.Fields, "enableOcr", out var enableOcr))
        {
            return Error(StatusCodes.Status400BadRequest, "オプションの値が不正です（true / false で指定してください）。");
        }

        // 分割しきい値をバイトへ換算する。未指定の場合はCore側の既定値(4MB)を使う。
        // 数値ではなく文字列で受け取り、InvariantCultureで解釈する（サーバーのカルチャに依存させないため）。
        // Coreは0以下を既定値へ丸めるが、極端に小さい値でも分割が細切れになるため画面と同じ範囲で検証する。
        long maxOutputSize = AnalyzerSettings.DefaultMaxOutputSize;
        if (form.Fields.TryGetValue("maxOutputSizeMb", out var maxOutputSizeMb) && !string.IsNullOrWhiteSpace(maxOutputSizeMb))
        {
            if (!double.TryParse(maxOutputSizeMb, NumberStyles.Float, CultureInfo.InvariantCulture, out var requestedMb)
                || requestedMb < MinOutputSizeMb
                || requestedMb > MaxOutputSizeMb)
            {
                return Error(StatusCodes.Status400BadRequest, $"出力ファイルの分割サイズは {MinOutputSizeMb}～{MaxOutputSizeMb} MB の範囲で指定してください。");
            }

            maxOutputSize = (long)(requestedMb * 1024 * 1024);
        }

        // 2. ZIPを手動で展開する。エントリ名のエンコーディングを自動判定（Win=Shift_JIS / mac=UTF-8）
        //    しつつ、ZIP爆弾対策（サイズ・件数の上限）とパストラバーサル対策を同時に行う。
        //    Latin1で開くことで、フラグ未設定エントリのファイル名を生バイトのまま取得する。
        //    なお .NET は各エントリをヘッダに記載された展開後サイズで打ち切って展開するため、
        //    サイズを偽装したZIPでも展開量は下記の合計チェックの範囲に収まる。
        try
        {
            using var archive = ZipFile.Open(uploadZipPath, ZipArchiveMode.Read, Encoding.Latin1);
            if (archive.Entries.Count > limits.MaxEntryCount)
            {
                return Error(StatusCodes.Status400BadRequest, "ZIP内のファイル数が多すぎます。");
            }

            // パストラバーサル判定の基準となる展開先ルートの絶対パス（末尾に区切り文字を付与）
            var extractRoot = Path.GetFullPath(extractTargetDir) + Path.DirectorySeparatorChar;

            long totalUncompressed = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 暗号化（パスワード付き）エントリは .NET が復号せずに暗号データのまま展開してしまうため、明示的に拒否する
                if (entry.IsEncrypted)
                {
                    return Error(StatusCodes.Status400BadRequest, "パスワード付きのZIPファイルは解析できません。パスワードを解除してからアップロードしてください。");
                }

                totalUncompressed += entry.Length;
                if (totalUncompressed > maxExtractedBytes)
                {
                    return Error(StatusCodes.Status400BadRequest, "展開後のサイズが上限を超えています。");
                }

                var decodedName = DecodeZipEntryName(entry.FullName);

                // パストラバーサル対策：展開先ルート配下に収まることを検証
                var destinationPath = Path.GetFullPath(Path.Combine(extractTargetDir, decodedName));
                if (!destinationPath.StartsWith(extractRoot, StringComparison.Ordinal))
                {
                    return Error(StatusCodes.Status400BadRequest, "不正なパスを含むエントリが含まれています。");
                }

                // ディレクトリエントリ（名前が区切り文字で終わる）は作成のみ
                if (decodedName.EndsWith('/') || decodedName.EndsWith('\\'))
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                entry.ExtractToFile(destinationPath, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            // 壊れたZIP・暗号化ZIP・非対応の圧縮方式など、利用者側の入力に起因するもの
            logger.LogInformation(ex, "アップロードされたZIPを展開できませんでした。");
            return Error(StatusCodes.Status400BadRequest, "ZIPファイルを展開できませんでした。ファイルが壊れていないか、パスワード付きでないかを確認してください。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 3. ProjectAnalyzerの設定と実行
        // 画面から受け取ったフラグを設定に反映
        var settings = SettingsLoader.Load(
            projectPath: extractTargetDir,
            outputPath: outputDir,
            outputToFile: true, // これはシステム要件として固定
            omitCodeBlockTicks: omitCodeBlockTicks,
            outputPerFile: outputPerFile,
            sanitizeHtmlTags: sanitizeHtmlTags,
            removeIndent: removeIndent,
            enableOcr: enableOcr,
            // 出力Markdownが大きい場合にセクション（Excelのシート／PowerPointのスライド／Wordの見出し／OneNoteのページ）
            // 単位で分割するしきい値。NotebookLM等の1ソースあたりの上限に合わせて調整する。
            maxOutputSize: maxOutputSize
        );

        // CoreのAnalyzerを使用して解析を実行（Core側が中断に対応していないため、開始後は完了まで実行される）
        using (var analyzer = new Analyzer(settings))
        {
            analyzer.Analyze();
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 4. 出力されたMarkdownファイル群をZIP化する。
        //    エンコーディングを指定しない（null）ことで、非ASCIIのファイル名はUTF-8で書き込まれ、
        //    言語エンコーディングフラグも付与される。これによりmacOSと最新Windowsの双方で
        //    正しく解凍できる（クロスプラットフォーム対応）。
        //    結果ZIPは作業フォルダの外に置き、FileOptions.DeleteOnClose によりレスポンス送信完了後
        //    （または例外時の破棄時）に自動削除する。Unix系では所有者のみ読み書き可(0600)で作成する。
        var resultStreamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            resultStreamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var resultZipPath = Path.Combine(Path.GetTempPath(), $"{ResultFilePrefix}{Guid.NewGuid():N}.zip");
        resultStream = new FileStream(resultZipPath, resultStreamOptions);
        ZipFile.CreateFromDirectory(outputDir, resultStream, CompressionLevel.Optimal, includeBaseDirectory: false);
        resultStream.Position = 0;

        // 5. 結果ZIPをストリームとして返す（メモリ全読みを避ける）。ストリームの破棄は応答側に任せる。
        var result = Results.File(resultStream, "application/zip", "AnalysisResult.zip");
        resultStream = null;
        return result;
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        // 利用者が接続を切った場合は、以降の処理を打ち切る（応答は届かないため何も返さない）
        logger.LogInformation("クライアントが切断したため解析を中断しました。");
        return Results.Empty;
    }
    catch (BadHttpRequestException ex)
    {
        // 本文がサイズ上限を超えた・途中で途切れた等、リクエスト自体の問題
        logger.LogInformation(ex, "アップロードの受信に失敗しました。");
        return ex.StatusCode == StatusCodes.Status413PayloadTooLarge
            ? Error(StatusCodes.Status413PayloadTooLarge, $"ファイルサイズが上限（{limits.MaxUploadSizeMb}MB）を超えています。")
            : Error(StatusCodes.Status400BadRequest, "アップロードの受信に失敗しました。");
    }
    catch (Exception ex)
    {
        // 詳細はサーバーログにのみ記録し、利用者には汎用メッセージを返す
        logger.LogError(ex, "ZIP分析処理中にエラーが発生しました。");
        return Error(StatusCodes.Status500InternalServerError, "処理中にエラーが発生しました。時間をおいて再度お試しください。");
    }
    finally
    {
        // 返却前の結果ZIPが残っていれば破棄（DeleteOnCloseにより削除される）
        resultStream?.Dispose();
        // 処理が終わったら作業用一時ディレクトリを削除してクリーンアップ
        TryDeleteDirectory(workDir?.FullName);
        analysisSlots.Release();
    }
});

app.Run();

// エラー応答は ProblemDetails(JSON) の detail に利用者向けメッセージを入れて返す
static IResult Error(int statusCode, string message) =>
    Results.Problem(detail: message, statusCode: statusCode);

// フォーム項目を true / false として解釈する。未指定は false とみなす。
static bool TryGetBool(Dictionary<string, string> fields, string name, out bool value)
{
    value = false;
    return !fields.TryGetValue(name, out var raw) || string.IsNullOrEmpty(raw) || bool.TryParse(raw, out value);
}

// multipart/form-data を読み取り、"file" パートを savePath へ保存し、テキスト項目を辞書で返す。
static async Task<UploadForm> ReadUploadFormAsync(HttpRequest request, string savePath, CancellationToken cancellationToken)
{
    if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
        || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
    {
        return UploadForm.Fail("multipart/form-data 形式で送信してください。");
    }

    var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
    if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 70)
    {
        return UploadForm.Fail("multipart/form-data の boundary が不正です。");
    }

    var reader = new MultipartReader(boundary, request.Body);
    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
    var fileReceived = false;
    var sectionCount = 0;

    MultipartSection? section;
    while ((section = await reader.ReadNextSectionAsync(cancellationToken)) is not null)
    {
        if (++sectionCount > MaxFormSections)
        {
            return UploadForm.Fail("フォームの項目数が多すぎます。");
        }

        // 読み取らなかったパートの本文は、次の ReadNextSectionAsync で読み飛ばされる
        if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
        {
            continue;
        }

        var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
        if (disposition.IsFileDisposition())
        {
            if (name != "file" || fileReceived)
            {
                continue;
            }

            var fileName = disposition.FileNameStar.HasValue
                ? disposition.FileNameStar.Value
                : HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
            if (string.IsNullOrEmpty(fileName) || !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return UploadForm.Fail("ZIPファイルをアップロードしてください。");
            }

            await using (var fileStream = new FileStream(savePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await section.Body.CopyToAsync(fileStream, cancellationToken);
                if (fileStream.Length == 0)
                {
                    return UploadForm.Fail("ファイルが空です。");
                }
            }

            fileReceived = true;
        }
        else if (disposition.IsFormDisposition() && !string.IsNullOrEmpty(name))
        {
            var value = await ReadLimitedStringAsync(section.Body, MaxFormFieldLength, cancellationToken);
            if (value is null)
            {
                return UploadForm.Fail("フォームの値が長すぎます。");
            }

            fields[name] = value;
        }
    }

    return fileReceived ? new UploadForm(fields, null) : UploadForm.Fail("ファイルが選択されていません。");
}

// テキスト項目を最大 maxLength 文字まで読み取る。超える場合は null を返す。
static async Task<string?> ReadLimitedStringAsync(Stream body, int maxLength, CancellationToken cancellationToken)
{
    using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
    var buffer = new char[maxLength + 1];
    var total = 0;
    int read;
    while (total < buffer.Length && (read = await reader.ReadAsync(buffer.AsMemory(total), cancellationToken)) > 0)
    {
        total += read;
    }

    return total > maxLength ? null : new string(buffer, 0, total);
}

// アップロードフォームの読み取り結果
sealed record UploadForm(Dictionary<string, string> Fields, string? Error)
{
    public static UploadForm Fail(string error) => new(new Dictionary<string, string>(), error);
}

// appsettings.json の "AnalysisLimits" セクションに対応する上限値
sealed class AnalysisLimits
{
    public const string SectionName = "AnalysisLimits";

    /// <summary>同時に実行できる解析の数。超えた要求は 503 で即時に拒否する。</summary>
    public int MaxConcurrentAnalyses { get; set; } = 2;

    /// <summary>アップロードできるZIPファイルの最大サイズ（MB）。IISでは web.config の maxAllowedContentLength も合わせること。</summary>
    public int MaxUploadSizeMb { get; set; } = 100;

    /// <summary>ZIP展開後の合計サイズの上限（MB）。</summary>
    public int MaxExtractedSizeMb { get; set; } = 500;

    /// <summary>ZIP内のエントリ数の上限。</summary>
    public int MaxEntryCount { get; set; } = 10_000;

    /// <summary>解析を受け付けるために必要な一時領域の空き容量（MB）。0で確認しない。</summary>
    public int MinFreeDiskSpaceMb { get; set; } = 2048;

    public void Validate()
    {
        if (MaxConcurrentAnalyses < 1) Throw(nameof(MaxConcurrentAnalyses), "1 以上");
        if (MaxUploadSizeMb < 1) Throw(nameof(MaxUploadSizeMb), "1 以上");
        if (MaxExtractedSizeMb < 1) Throw(nameof(MaxExtractedSizeMb), "1 以上");
        if (MaxEntryCount < 1) Throw(nameof(MaxEntryCount), "1 以上");
        if (MinFreeDiskSpaceMb < 0) Throw(nameof(MinFreeDiskSpaceMb), "0 以上");

        static void Throw(string name, string condition) =>
            throw new InvalidOperationException($"設定 {SectionName}:{name} は {condition}の値を指定してください。");
    }
}
