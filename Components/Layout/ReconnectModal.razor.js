// 接続状態の通知と、再試行・再開ボタンのイベント処理を登録する。
// reconnectModal：接続状態や再試行操作を表示するダイアログ要素。
const reconnectModal = document.getElementById("components-reconnect-modal");
reconnectModal.addEventListener("components-reconnect-state-changed", handleReconnectStateChanged);

// retryButton：接続の再試行を開始するボタン要素。
const retryButton = document.getElementById("components-reconnect-button");
retryButton.addEventListener("click", retry);

// resumeButton：一時停止した回線の再開を開始するボタン要素。
const resumeButton = document.getElementById("components-resume-button");
resumeButton.addEventListener("click", resume);

/**
 * 接続状態の通知に応じ、ダイアログ表示・再試行・再読込を切り替える。
 * @param {CustomEvent} event detail.stateに接続状態を持つイベント。
 * @returns {void} 戻り値はありません。
 */
function handleReconnectStateChanged(event) {
    // showは待機表示、hideは閉じる、failedは再表示待ち、rejectedは再読込に分ける。
    if (event.detail.state === "show") {
        reconnectModal.showModal();
    } else if (event.detail.state === "hide") {
        reconnectModal.close();
    } else if (event.detail.state === "failed") {
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
    } else if (event.detail.state === "rejected") {
        location.reload();
    }
}

/**
 * 接続を再試行し、失敗時は回線の再開またはページ再読込を試みる。
 * 引数はありません。
 * @returns {Promise<void>} 再接続・再開の試行完了。
 */
async function retry() {
    document.removeEventListener("visibilitychange", retryWhenDocumentBecomesVisible);

    try {
        // サーバーへの再接続を試し、元の回線を使えない場合は再開処理へ進む。
        // 再接続の非同期処理は、次の結果を返す。
        // - true：再接続に成功した。
        // - false：サーバーには到達したが、回線ID不明などの理由で接続を拒否された。
        // - 例外：サーバーへ到達できなかった。同期・非同期のどちらでも発生し得る。
        // successful：再接続または回線再開の成否。成功ならtrue。
        const successful = await Blazor.reconnect();
        // サーバーが接続を拒否した場合は、回線再開またはページ再読込へ進む。
        if (!successful) {
            // サーバーには到達したが、元の回線は利用できない。
            // 回線を再開できなければ、利用を再開できるようページを読み直す。
            // resumeSuccessful：接続拒否後に試みた回線再開の成否。
            const resumeSuccessful = await Blazor.resumeCircuit();
            // 再開にも失敗したら再読込し、成功したらダイアログを閉じる。
            if (!resumeSuccessful) {
                location.reload();
            } else {
                reconnectModal.close();
            }
        }
    }
    // err：再接続中に発生した例外。詳細は利用者へ表示しない。
    // 再接続中に例外が発生した場合は、ページが再表示されたときに再試行するよう予約する。
    catch (err) {
        // 例外が発生したため、サーバーが利用可能になるまでページの再表示を待つ。
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
    }
}

/**
 * 一時停止したBlazor回線の再開を試みる。
 * 引数はありません。
 * @returns {Promise<void>} 再開の試行完了。
 */
async function resume() {
    try {
        // 一時停止した回線を再開し、再開できなければページを読み直す。
        // successful：再接続または回線再開の成否。成功ならtrue。
        const successful = await Blazor.resumeCircuit();
        // 回線を再開できなければ、新しい接続でページを読み直す。
        if (!successful) {
            location.reload();
        }
    }
    // 回線の再開中に例外が発生した場合は、ダイアログを再開失敗の表示へ切り替える。
    catch {
        reconnectModal.classList.replace("components-reconnect-paused", "components-reconnect-resume-failed");
    }
}

/**
 * ページが再表示された場合だけ接続を再試行する。
 * 引数はありません。
 * @returns {Promise<void>} 必要な再試行の完了。
 */
async function retryWhenDocumentBecomesVisible() {
    // 非表示の間は再試行せず、利用者がページへ戻ったときに実行する。
    if (document.visibilityState === "visible") {
        await retry();
    }
}
