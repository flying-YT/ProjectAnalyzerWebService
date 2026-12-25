// サーバー側の上限値（/api/limits から取得して上書きする。取得できない場合はこの既定値を使う）
const limits = {
    maxUploadSizeMb: 100,
    maxExtractedSizeMb: 500,
    maxEntryCount: 10000,
    minOutputSizeMb: 0.5,
    maxOutputSizeMb: 50
};

// 上限値をサーバーから取得し、画面の表示（data-limit 属性の要素）へ反映する
fetch('/api/limits')
    .then(response => response.ok ? response.json() : null)
    .then(serverLimits => {
        if (!serverLimits) return;
        Object.assign(limits, serverLimits);
        document.querySelectorAll('[data-limit]').forEach(el => {
            const value = limits[el.dataset.limit];
            if (typeof value === 'number') {
                el.textContent = value.toLocaleString('ja-JP');
            }
        });
    })
    .catch(() => { /* 既定値の表示のまま使う */ });

// エラー応答（ProblemDetails の JSON）から利用者向けメッセージを取り出す
async function readErrorMessage(response) {
    const text = await response.text();
    try {
        const problem = JSON.parse(text);
        if (problem && typeof problem.detail === 'string') return problem.detail;
        if (problem && typeof problem.title === 'string') return problem.title;
    } catch {
        // JSON でない応答（プロキシ等が返したもの）はステータスで表す
    }
    if (response.status === 413) return `ファイルサイズが上限（${limits.maxUploadSizeMb}MB）を超えています。`;
    if (response.status === 503) return 'サーバーが混雑しています。しばらく待ってから再度お試しください。';
    return `サーバーがエラーを返しました（HTTP ${response.status}）。`;
}

// 選択されたファイル名を表示する処理
document.getElementById('zipFile').addEventListener('change', function(e) {
    const fileName = e.target.files[0]?.name || '';
    document.getElementById('fileNameDisplay').textContent = fileName;
});

// フォーム送信処理
document.getElementById('uploadForm').addEventListener('submit', async (e) => {
    e.preventDefault();
    const fileInput = document.getElementById('zipFile');
    if (fileInput.files.length === 0) return;

    const submitBtn = document.getElementById('submitBtn');
    const loadingText = document.getElementById('loadingText');
    const messageEl = document.getElementById('message');

    // 送信前にファイルサイズの上限をチェック（サーバー側で本文受信前に遮断される前に分かりやすく通知する）
    if (fileInput.files[0].size > limits.maxUploadSizeMb * 1024 * 1024) {
        messageEl.textContent = `エラー: ファイルサイズが上限（${limits.maxUploadSizeMb}MB）を超えています。`;
        messageEl.className = 'message error';
        return;
    }

    // 分割サイズの入力値を検証（サーバー側の許容範囲と一致させる）
    const maxOutputSizeMb = parseFloat(document.getElementById('maxOutputSizeMb').value);
    if (!Number.isFinite(maxOutputSizeMb) || maxOutputSizeMb < limits.minOutputSizeMb || maxOutputSizeMb > limits.maxOutputSizeMb) {
        messageEl.textContent = `エラー: 出力ファイルの分割サイズは ${limits.minOutputSizeMb}～${limits.maxOutputSizeMb} MB の範囲で指定してください。`;
        messageEl.className = 'message error';
        return;
    }

    // フォームデータの構築（ファイルと各設定値の送信）
    const formData = new FormData();
    formData.append('omitCodeBlockTicks', document.getElementById('omitCodeBlockTicks').checked);
    formData.append('outputPerFile', document.getElementById('outputPerFile').checked);
    formData.append('sanitizeHtmlTags', document.getElementById('sanitizeHtmlTags').checked);
    formData.append('removeIndent', document.getElementById('removeIndent').checked);
    formData.append('enableOcr', document.getElementById('enableOcr').checked);
    formData.append('maxOutputSizeMb', maxOutputSizeMb);
    formData.append('file', fileInput.files[0]);

    // UI状態の更新
    submitBtn.disabled = true;
    loadingText.style.display = 'block';
    messageEl.textContent = '';
    messageEl.className = 'message';

    try {
        const response = await fetch('/api/analyze', {
            method: 'POST',
            // サーバーは外部サイトからの送信（CSRF）を防ぐため、このヘッダーが無い要求を拒否する
            headers: { 'X-Requested-With': 'XMLHttpRequest' },
            body: formData
        });

        if (response.ok) {
            // ダウンロード処理
            const blob = await response.blob();
            const url = window.URL.createObjectURL(blob);
            const a = document.createElement('a');
            a.href = url;
            a.download = 'AnalysisResult.zip';
            document.body.appendChild(a);
            a.click();
            a.remove();
            window.URL.revokeObjectURL(url);

            messageEl.textContent = '解析が完了し、ダウンロードが開始されました！';
            messageEl.classList.add('success');
        } else {
            messageEl.textContent = 'エラー: ' + await readErrorMessage(response);
            messageEl.classList.add('error');
        }
    } catch (error) {
        // サーバーが混雑等でアップロードの受信途中に応答を返した場合も、ブラウザによってはここに来る
        messageEl.textContent = '通信エラーが発生しました。サーバーが起動しているか、混雑していないかを確認し、しばらく待ってから再度お試しください。';
        messageEl.classList.add('error');
    } finally {
        submitBtn.disabled = false;
        loadingText.style.display = 'none';
    }
});
