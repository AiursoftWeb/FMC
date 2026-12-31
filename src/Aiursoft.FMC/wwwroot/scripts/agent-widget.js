(() => {
    "use strict";

    const STORAGE_KEY = "fmc.floatingAssistant.v1";

    let cachedUiLabels = null;
    function getUiLabels() {
        if (cachedUiLabels) return cachedUiLabels;
        try {
            const raw = document.getElementById("fmc-agent-ui-labels")?.textContent || "{}";
            cachedUiLabels = JSON.parse(raw);
        } catch {
            cachedUiLabels = {};
        }
        return cachedUiLabels;
    }

    function formatApprovalValue(key, val) {
        const labels = getUiLabels();
        const str = String(val ?? "");
        if (str === "true") return labels.yes || "Yes";
        if (str === "false") return labels.no || "No";
        if (key === "template" && labels.templates && labels.templates[str]) {
            return labels.templates[str];
        }
        return str;
    }

    function readField(obj, camel, pascal) {
        if (!obj) return undefined;
        return obj[camel] !== undefined ? obj[camel] : obj[pascal];
    }

    function resolveSameOriginUrl(rawUrl) {
        if (!rawUrl || typeof rawUrl !== "string") return null;
        try {
            const parsed = new URL(rawUrl, window.location.origin);
            if (parsed.origin !== window.location.origin) return null;
            if (!["http:", "https:"].includes(parsed.protocol)) return null;
            return parsed.href;
        } catch {
            return null;
        }
    }

    function sanitizeRenderedAssistantHtml(fragment) {
        for (const el of Array.from(fragment.querySelectorAll("script, iframe, object, embed, form, style, svg, math, base, meta, link, template, audio, video, canvas, noscript"))) {
            el.remove();
        }
        for (const el of Array.from(fragment.querySelectorAll("*"))) {
            for (const attr of Array.from(el.attributes)) {
                const lower = attr.name.toLowerCase();
                if (lower.startsWith("on") || lower === "style" || lower === "srcdoc" || lower === "xlink:href") {
                    el.removeAttribute(attr.name);
                }
            }
        }
        for (const img of Array.from(fragment.querySelectorAll("img"))) {
            img.removeAttribute("srcset");
            img.removeAttribute("sizes");
            img.removeAttribute("ping");
            const safeSrc = resolveSameOriginUrl(img.getAttribute("src"));
            if (!safeSrc) {
                img.remove();
            } else {
                img.setAttribute("src", safeSrc);
                img.setAttribute("referrerpolicy", "no-referrer");
                img.setAttribute("loading", "lazy");
            }
        }
        for (const source of Array.from(fragment.querySelectorAll("source"))) {
            source.removeAttribute("srcset");
            const safeSrc = resolveSameOriginUrl(source.getAttribute("src"));
            if (!safeSrc) source.remove();
            else source.setAttribute("src", safeSrc);
        }
        for (const anchor of Array.from(fragment.querySelectorAll("a"))) {
            const rawHref = anchor.getAttribute("href");
            if (!rawHref) continue;
            try {
                const parsed = new URL(rawHref, window.location.origin);
                if (!["http:", "https:"].includes(parsed.protocol)) {
                    anchor.removeAttribute("href");
                    anchor.removeAttribute("target");
                    anchor.removeAttribute("rel");
                    continue;
                }
                if (parsed.origin !== window.location.origin) {
                    anchor.setAttribute("href", parsed.href);
                    anchor.setAttribute("target", "_blank");
                    anchor.setAttribute("rel", "noopener noreferrer nofollow");
                }
            } catch {
                anchor.removeAttribute("href");
                anchor.removeAttribute("target");
                anchor.removeAttribute("rel");
            }
        }
    }

    function renderMarkdownSafe(target, markdownText) {
        try {
            const renderFn = window.AiursoftMarkdownUi?.renderMarkdown;
            if (typeof renderFn !== "function") throw new Error("Markdown renderer unavailable");
            const template = document.createElement("template");
            template.innerHTML = renderFn(markdownText || "");
            sanitizeRenderedAssistantHtml(template.content);
            target.style.whiteSpace = "";
            target.replaceChildren(template.content);
        } catch {
            target.style.whiteSpace = "pre-wrap";
            target.textContent = markdownText || "";
        }
    }

    function localizeToolStatus(rawStatus, dataset) {
        const key = String(rawStatus || "").toLowerCase();
        switch (key) {
            case "proposed": return dataset?.statusProposed || rawStatus;
            case "started": return dataset?.statusStarted || rawStatus;
            case "succeeded": return dataset?.statusSucceeded || rawStatus;
            case "failed": return dataset?.statusFailed || rawStatus;
            case "deferred": return dataset?.statusDeferred || rawStatus;
            case "rejected": return dataset?.statusRejected || rawStatus;
            default: return rawStatus || "";
        }
    }

    function buildCollapsibleToolTraces(traces, dataset) {
        if (!Array.isArray(traces) || traces.length === 0) return null;

        const details = document.createElement("details");
        details.className = "fmc-tool-details";

        const summary = document.createElement("summary");
        const toolOnlyTraces = traces.filter(t => readField(t, "status", "Status") !== "Note");
        const completedCount = toolOnlyTraces.filter(t => {
            const s = readField(t, "status", "Status");
            return s === "Succeeded" || s === "Failed" || s === "Rejected";
        }).length || toolOnlyTraces.length;
        summary.textContent = (dataset?.toolsSummary || "Tool calls ({0})").replace("{0}", String(completedCount));
        details.appendChild(summary);

        const list = document.createElement("ul");
        list.className = "fmc-tool-list";
        for (const trace of traces) {
            const name = readField(trace, "toolName", "ToolName") || "tool";
            const status = readField(trace, "status", "Status") || "";
            const args = readField(trace, "argumentsSummary", "ArgumentsSummary");
            const err = readField(trace, "error", "Error");
            const noteText = readField(trace, "noteText", "NoteText");

            const li = document.createElement("li");
            if (status === "Note" && noteText) {
                li.className = "fmc-tool-note fmc-assistant-markdown";
                renderMarkdownSafe(li, noteText);
                list.appendChild(li);
                continue;
            }

            li.className = "fmc-tool-item";

            const code = document.createElement("code");
            code.textContent = name;
            li.appendChild(code);

            if (status) {
                const badge = document.createElement("span");
                badge.className = `fmc-tool-status fmc-tool-status-${status.toLowerCase()}`;
                badge.textContent = localizeToolStatus(status, dataset);
                li.appendChild(badge);
            }

            if (args) {
                const argsSpan = document.createElement("span");
                argsSpan.className = "fmc-tool-args";
                argsSpan.textContent = args;
                li.appendChild(argsSpan);
            }

            if (err) {
                const errSpan = document.createElement("span");
                errSpan.className = "text-danger";
                errSpan.textContent = err;
                li.appendChild(errSpan);
            }

            list.appendChild(li);
        }
        details.appendChild(list);
        return details;
    }

    function createAgentSession(config) {
        const form = config.formEl;
        const input = config.inputEl;
        const viewport = config.viewportEl;
        const welcome = config.welcomeEl;
        const messagesEl = config.messagesEl;
        const approvalsEl = config.approvalsEl;
        const liveEl = config.liveEl;
        const statusEl = config.statusEl;
        const sendBtn = config.sendBtn;
        const stopBtn = config.stopBtn;
        const attachBtn = config.attachBtn;
        const fileInput = config.fileInput;
        const attachmentsEl = config.attachmentsEl;

        let conversationId = config.initialConversationId || null;
        let busy = false;
        let awaitingApproval = false;
        let generation = 0;
        let version = -1;
        let pollTimer = null;
        let activeEventSource = null;
        let streamingEl = null;
        let streamingContentEl = null;
        let streamingText = "";
        let streamingRenderScheduled = false;
        let lastSubmittedPrompt = "";
        let stagedAttachments = [];

        function getCsrfToken() {
            return form.querySelector("input[name='__RequestVerificationToken']")?.value || "";
        }

        function isNearBottom() {
            return viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight < 64;
        }

        function scrollToBottom(force) {
            if (force || isNearBottom()) {
                viewport.scrollTop = viewport.scrollHeight;
            }
        }

        function syncWelcomeVisibility() {
            if (!welcome) return;
            const hasContent = messagesEl.children.length > 0
                || (approvalsEl && !approvalsEl.hidden)
                || (liveEl && !liveEl.hidden);
            welcome.hidden = hasContent;
        }

        function autoResizeTextarea() {
            if (!input.value) {
                input.style.height = "";
                input.style.overflowY = "hidden";
            } else {
                input.style.height = "auto";
                const next = Math.min(input.scrollHeight, 112);
                input.style.height = `${next}px`;
                input.style.overflowY = input.scrollHeight > 112 ? "auto" : "hidden";
            }
            updateButtons();
        }

        function updateButtons() {
            if (sendBtn) sendBtn.disabled = busy || awaitingApproval || input.disabled || input.value.trim().length === 0;
            if (stopBtn) stopBtn.hidden = !busy;
        }

        function renderStagedAttachments() {
            if (!attachmentsEl) return;
            attachmentsEl.replaceChildren();
            if (stagedAttachments.length === 0) {
                attachmentsEl.hidden = true;
                return;
            }
            const labels = getUiLabels();
            for (let idx = 0; idx < stagedAttachments.length; idx++) {
                const item = stagedAttachments[idx];
                const chip = document.createElement("span");
                chip.className = "fmc-staged-file-chip";
                const text = document.createElement("span");
                let labelText = `📎 ${item.fileName}`;
                if (item.parsedInvoice?.totalAmountWithTax) {
                    labelText += ` (${labels.parsedXmlHint || "e-Invoice"}: ¥${item.parsedInvoice.totalAmountWithTax})`;
                }
                text.textContent = labelText;

                const removeBtn = document.createElement("button");
                removeBtn.type = "button";
                removeBtn.className = "fmc-staged-file-remove";
                removeBtn.textContent = "×";
                removeBtn.addEventListener("click", () => {
                    stagedAttachments.splice(idx, 1);
                    renderStagedAttachments();
                });

                chip.append(text, removeBtn);
                attachmentsEl.appendChild(chip);
            }
            attachmentsEl.hidden = false;
        }

        async function uploadChatAttachment(file) {
            if (!file || !form.dataset.upload) return;
            const labels = getUiLabels();
            setStatusBanner("", false);
            if (attachBtn) attachBtn.disabled = true;
            try {
                const formData = new FormData();
                formData.append("file", file);
                const token = getCsrfToken();
                const resp = await fetch(form.dataset.upload, {
                    method: "POST",
                    credentials: "same-origin",
                    headers: token ? { RequestVerificationToken: token } : {},
                    body: formData
                });
                const payload = await resp.json().catch(() => ({}));
                if (!resp.ok) {
                    throw new Error(readField(payload, "errorMessage", "ErrorMessage") || labels.uploadFailed || "Upload failed.");
                }
                stagedAttachments.push({
                    storagePath: readField(payload, "storagePath", "StoragePath"),
                    fileName: readField(payload, "fileName", "FileName") || file.name,
                    kind: readField(payload, "kind", "Kind") || "Invoice",
                    parsedInvoice: readField(payload, "parsedInvoice", "ParsedInvoice") || null
                });
                renderStagedAttachments();
                if (!input.value.trim()) {
                    input.focus();
                }
            } catch (err) {
                setStatusBanner(err.message || labels.uploadFailed || "Attachment upload failed.", false);
            } finally {
                if (attachBtn) attachBtn.disabled = false;
                if (fileInput) fileInput.value = "";
            }
        }

        function renderPendingApprovals(approvals, noticeText, priorTools) {
            if (!approvalsEl) return;
            approvalsEl.replaceChildren();
            if (!Array.isArray(approvals) || approvals.length === 0) {
                approvalsEl.hidden = true;
                awaitingApproval = false;
                updateButtons();
                syncWelcomeVisibility();
                return;
            }

            awaitingApproval = true;
            updateButtons();
            const labels = getUiLabels();

            // Show collapsible prior tool/note trail and the assistant's pre-approval explanation above the approval card
            const priorDetails = buildCollapsibleToolTraces(priorTools, form.dataset);
            if (priorDetails) {
                approvalsEl.appendChild(priorDetails);
            }

            if (typeof noticeText === "string" && noticeText.trim().length > 0) {
                const noticeBox = document.createElement("div");
                noticeBox.className = "fmc-approval-notice fmc-assistant-markdown";
                renderMarkdownSafe(noticeBox, noticeText.trim());
                approvalsEl.appendChild(noticeBox);
            }

            for (const item of approvals) {
                const callId = readField(item, "callId", "CallId") || "";
                const toolName = readField(item, "toolName", "ToolName") || "write_tool";
                const args = readField(item, "arguments", "Arguments") || {};

                const card = document.createElement("div");
                card.className = "fmc-approval-card";

                const head = document.createElement("div");
                head.className = "fmc-approval-head";
                const titleSpan = document.createElement("span");
                titleSpan.textContent = (labels.tools && labels.tools[toolName]) || form.dataset.approvalTitle || "Approval Required: Database Write";
                const toolCode = document.createElement("code");
                toolCode.textContent = toolName;
                head.append(titleSpan, toolCode);

                const hint = document.createElement("div");
                hint.className = "fmc-approval-hint";
                hint.textContent = form.dataset.approvalHint || "Review the parameters below before allowing this write.";

                const table = document.createElement("table");
                table.className = "fmc-approval-params";
                const tbody = document.createElement("tbody");
                for (const [key, val] of Object.entries(args)) {
                    if (key === "attachmentStoragePath") continue; // Internal Vault path; attachmentFileName is shown instead
                    const tr = document.createElement("tr");
                    const th = document.createElement("th");
                    th.textContent = (labels.fields && labels.fields[key]) || key;
                    const td = document.createElement("td");
                    td.textContent = formatApprovalValue(key, val);
                    tr.append(th, td);
                    tbody.appendChild(tr);
                }
                table.appendChild(tbody);

                const actions = document.createElement("div");
                actions.className = "fmc-approval-actions";

                const approveBtn = document.createElement("button");
                approveBtn.type = "button";
                approveBtn.className = "btn btn-sm btn-success";
                approveBtn.textContent = form.dataset.approvalApprove || "Approve & Execute";

                const rejectBtn = document.createElement("button");
                rejectBtn.type = "button";
                rejectBtn.className = "btn btn-sm btn-outline-danger";
                rejectBtn.textContent = form.dataset.approvalReject || "Reject";

                approveBtn.addEventListener("click", () => {
                    approveBtn.disabled = true;
                    rejectBtn.disabled = true;
                    void submitApproval(callId, true, [approveBtn, rejectBtn]);
                });
                rejectBtn.addEventListener("click", () => {
                    approveBtn.disabled = true;
                    rejectBtn.disabled = true;
                    void submitApproval(callId, false, [approveBtn, rejectBtn]);
                });

                actions.append(approveBtn, rejectBtn);
                card.append(head, hint, table, actions);
                approvalsEl.appendChild(card);
            }

            approvalsEl.hidden = false;
            syncWelcomeVisibility();
            scrollToBottom(true);
        }

        async function submitApproval(callId, approve, actionButtons) {
            if (!conversationId || !callId) return;
            const endpoint = approve ? form.dataset.approve : form.dataset.reject;
            if (!endpoint) return;

            const currentGen = ++generation;
            setStatusBanner("", false);
            if (approve) {
                setBusy(true, false);
                renderLiveActivity([]);
            }

            try {
                const token = getCsrfToken();
                const resp = await fetch(endpoint, {
                    method: "POST",
                    credentials: "same-origin",
                    headers: {
                        "Content-Type": "application/json",
                        ...(token ? { RequestVerificationToken: token } : {})
                    },
                    body: JSON.stringify({ conversationId, callId })
                });
                const payload = await resp.json().catch(() => ({}));
                if (!resp.ok) {
                    throw new Error(readField(payload, "errorMessage", "ErrorMessage") || form.dataset.error);
                }
                if (!approve) {
                    await poll(currentGen);
                    input.focus();
                    return;
                }
                if (!openStream(currentGen)) {
                    await poll(currentGen);
                }
            } catch (err) {
                setBusy(false, false);
                for (const btn of actionButtons || []) {
                    btn.disabled = false;
                }
                setStatusBanner(err.message || form.dataset.error, false);
            }
        }

        function setBusy(nextBusy, cancelling) {
            busy = Boolean(nextBusy);
            updateButtons();
            if (!busy && liveEl) {
                liveEl.hidden = true;
                liveEl.replaceChildren();
            } else if (busy && cancelling && liveEl) {
                liveEl.hidden = false;
                liveEl.textContent = form.dataset.cancelling || "Stopping…";
            }
            syncWelcomeVisibility();
        }

        function setStatusBanner(message, allowRetry) {
            if (!statusEl) return;
            statusEl.replaceChildren();
            if (!message) {
                statusEl.hidden = true;
                return;
            }
            const span = document.createElement("span");
            span.textContent = message;
            statusEl.appendChild(span);

            if (allowRetry && lastSubmittedPrompt) {
                const retryBtn = document.createElement("button");
                retryBtn.type = "button";
                retryBtn.className = "btn btn-sm btn-outline-danger py-0 px-2";
                retryBtn.textContent = form.dataset.retry || "Retry";
                retryBtn.addEventListener("click", () => {
                    void sendMessage(lastSubmittedPrompt);
                });
                statusEl.appendChild(retryBtn);
            }
            statusEl.hidden = false;
        }

        function closeStream() {
            if (activeEventSource) {
                activeEventSource.close();
                activeEventSource = null;
            }
        }

        function clearStreamingBubble() {
            streamingText = "";
            streamingRenderScheduled = false;
            if (streamingEl) {
                streamingEl.remove();
                streamingEl = null;
                streamingContentEl = null;
            }
        }

        function ensureStreamingBubble() {
            if (streamingEl && streamingEl.isConnected) return streamingContentEl;
            const wrapper = document.createElement("article");
            wrapper.className = "fmc-msg fmc-msg-assistant fmc-msg-streaming";
            const bubble = document.createElement("div");
            bubble.className = "fmc-msg-bubble";
            const content = document.createElement("div");
            content.className = "fmc-assistant-markdown";
            bubble.appendChild(content);
            wrapper.appendChild(bubble);
            messagesEl.appendChild(wrapper);
            streamingEl = wrapper;
            streamingContentEl = content;
            syncWelcomeVisibility();
            return content;
        }

        function flushStreamingRender() {
            streamingRenderScheduled = false;
            if (!streamingText) {
                clearStreamingBubble();
                return;
            }
            const stick = isNearBottom();
            const content = ensureStreamingBubble();
            renderMarkdownSafe(content, streamingText);
            if (stick) scrollToBottom(true);
        }

        function applyStreamingDelta(delta, reset) {
            if (reset) {
                if (!delta) {
                    clearStreamingBubble();
                    return;
                }
                streamingText = "";
            }
            if (!delta) return;
            streamingText += delta;
            if (!streamingRenderScheduled) {
                streamingRenderScheduled = true;
                window.requestAnimationFrame(flushStreamingRender);
            }
        }

        function renderLiveActivity(activeTools) {
            if (!liveEl) return;
            liveEl.hidden = false;
            liveEl.replaceChildren();
            const title = document.createElement("div");
            title.textContent = form.dataset.thinking || "Querying ledger tools…";
            liveEl.appendChild(title);

            if (Array.isArray(activeTools) && activeTools.length > 0) {
                const latestNote = [...activeTools].reverse().find(t => readField(t, "status", "Status") === "Note" && readField(t, "noteText", "NoteText"));
                if (latestNote) {
                    const noteEl = document.createElement("div");
                    noteEl.className = "fmc-tool-note fmc-assistant-markdown mt-1";
                    renderMarkdownSafe(noteEl, readField(latestNote, "noteText", "NoteText"));
                    liveEl.appendChild(noteEl);
                }

                const toolEvents = activeTools.filter(t => readField(t, "status", "Status") !== "Note").slice(-6);
                if (toolEvents.length > 0) {
                    const list = document.createElement("ul");
                    list.className = "fmc-tool-list mt-1 pt-1";
                    for (const t of toolEvents) {
                        const li = document.createElement("li");
                        li.className = "fmc-tool-item";
                        const name = readField(t, "toolName", "ToolName") || "tool";
                        const status = readField(t, "status", "Status") || "";
                        const code = document.createElement("code");
                        code.textContent = name;
                        li.appendChild(code);
                        if (status) {
                            const badge = document.createElement("span");
                            badge.className = `fmc-tool-status fmc-tool-status-${status.toLowerCase()}`;
                            badge.textContent = localizeToolStatus(status, form.dataset);
                            li.appendChild(badge);
                        }
                        list.appendChild(li);
                    }
                    liveEl.appendChild(list);
                }
            }
            syncWelcomeVisibility();
            scrollToBottom(false);
        }

        function renderMessages(messages) {
            const stick = isNearBottom();
            messagesEl.replaceChildren();
            for (const msg of messages || []) {
                const role = readField(msg, "role", "Role") || "";
                const contentText = readField(msg, "content", "Content") || "";
                const traces = readField(msg, "toolTraces", "ToolTraces");

                const article = document.createElement("article");
                article.className = `fmc-msg ${role === "user" ? "fmc-msg-user" : "fmc-msg-assistant"}`;

                const bubble = document.createElement("div");
                bubble.className = "fmc-msg-bubble";

                if (role === "assistant") {
                    const details = buildCollapsibleToolTraces(traces, form.dataset);
                    if (details) bubble.appendChild(details);

                    const mdDiv = document.createElement("div");
                    mdDiv.className = "fmc-assistant-markdown";
                    renderMarkdownSafe(mdDiv, contentText);
                    bubble.appendChild(mdDiv);
                    article.appendChild(bubble);

                    const actions = document.createElement("div");
                    actions.className = "fmc-msg-actions";
                    const copyBtn = document.createElement("button");
                    copyBtn.type = "button";
                    copyBtn.className = "fmc-msg-action-btn";
                    copyBtn.textContent = form.dataset.copy || "Copy";
                    copyBtn.addEventListener("click", async () => {
                        try {
                            await navigator.clipboard.writeText(contentText);
                            copyBtn.textContent = form.dataset.copied || "Copied";
                            window.setTimeout(() => { copyBtn.textContent = form.dataset.copy || "Copy"; }, 1400);
                        } catch {
                            // Clipboard unavailable in insecure context.
                        }
                    });
                    actions.appendChild(copyBtn);
                    article.appendChild(actions);
                } else {
                    bubble.textContent = contentText;
                    article.appendChild(bubble);
                }

                messagesEl.appendChild(article);
            }

            if (streamingEl && streamingText) {
                messagesEl.appendChild(streamingEl);
            }
            syncWelcomeVisibility();
            if (stick) scrollToBottom(true);
        }

        function applySnapshot(data, currentGen) {
            if (currentGen !== generation) return false;
            const snapVersion = Number(readField(data, "version", "Version") ?? 0);
            if (snapVersion < version) return busy;

            const wasBusy = busy;
            version = snapVersion;
            renderMessages(readField(data, "messages", "Messages"));

            const state = readField(data, "state", "State");
            const activeTools = readField(data, "activeTools", "ActiveTools");
            const pendingApprovals = readField(data, "pendingApprovals", "PendingApprovals") || [];
            const pendingApprovalNotice = readField(data, "pendingApprovalNotice", "PendingApprovalNotice") || "";
            const snapStreamText = readField(data, "streamingText", "StreamingText");

            if (state === "Running" || state === "Cancelling") {
                renderPendingApprovals([]);
                setStatusBanner("", false);
                setBusy(true, state === "Cancelling");
                renderLiveActivity(activeTools);
                if (typeof snapStreamText === "string" && snapStreamText.length > streamingText.length) {
                    streamingText = snapStreamText;
                    flushStreamingRender();
                }
                return true;
            }

            if (state === "AwaitingApproval") {
                clearStreamingBubble();
                closeStream();
                setBusy(false, false);
                renderPendingApprovals(pendingApprovals, pendingApprovalNotice, activeTools);
                setStatusBanner("", false);
                config.onTurnFinished?.(wasBusy, state);
                return false;
            }

            renderPendingApprovals([]);
            clearStreamingBubble();
            closeStream();
            setBusy(false, false);
            config.onTurnFinished?.(wasBusy, state);

            if (state === "Error") {
                setStatusBanner(readField(data, "errorMessage", "ErrorMessage") || form.dataset.error, true);
            } else if (state === "Cancelled") {
                setStatusBanner(form.dataset.cancelled || "Stopped generating.", true);
            } else {
                setStatusBanner("", false);
            }
            return false;
        }

        function openStream(currentGen) {
            if (currentGen !== generation || !conversationId) return false;
            if (typeof window.EventSource !== "function" || !form.dataset.stream) return false;
            closeStream();
            window.clearTimeout(pollTimer);

            const url = `${form.dataset.stream}?conversationId=${encodeURIComponent(conversationId)}`;
            const es = new window.EventSource(url);
            activeEventSource = es;

            es.addEventListener("delta", event => {
                if (currentGen !== generation || activeEventSource !== es) return;
                try {
                    const payload = JSON.parse(event.data);
                    applyStreamingDelta(readField(payload, "text", "Text") || "", readField(payload, "reset", "Reset") === true);
                } catch {
                    // Ignore malformed delta frame.
                }
            });

            es.addEventListener("snapshot", event => {
                if (currentGen !== generation || activeEventSource !== es) return;
                try {
                    const data = JSON.parse(event.data);
                    const stillRunning = applySnapshot(data, currentGen);
                    if (!stillRunning) closeStream();
                } catch {
                    // Ignore malformed snapshot frame.
                }
            });

            es.onerror = () => {
                if (currentGen !== generation || activeEventSource !== es) return;
                closeStream();
                // Graceful automatic fallback to polling when SSE disconnects
                pollTimer = window.setTimeout(() => void poll(currentGen), 600);
            };
            return true;
        }

        async function poll(currentGen) {
            if (currentGen !== generation || !conversationId) return;
            try {
                const resp = await fetch(`${form.dataset.status}?conversationId=${encodeURIComponent(conversationId)}`, {
                    credentials: "same-origin",
                    cache: "no-store"
                });
                if (resp.status === 404) {
                    conversationId = null;
                    config.onConversationChanged?.(null);
                    setBusy(false, false);
                    return;
                }
                if (!resp.ok) throw new Error(form.dataset.error || "Request failed.");
                const data = await resp.json();
                const stillRunning = applySnapshot(data, currentGen);
                if (stillRunning) {
                    if (!activeEventSource && !openStream(currentGen)) {
                        pollTimer = window.setTimeout(() => void poll(currentGen), 700);
                    }
                }
            } catch (err) {
                setBusy(false, false);
                setStatusBanner(err.message || form.dataset.error, true);
            }
        }

        async function sendMessage(rawText) {
            const text = String(rawText || "").trim();
            if (!text || busy) return;
            lastSubmittedPrompt = text;
            const currentGen = ++generation;
            setStatusBanner("", false);
            setBusy(true, false);
            renderLiveActivity([]);

            try {
                const token = getCsrfToken();
                const attachmentsToSend = stagedAttachments.map(a => ({
                    storagePath: a.storagePath,
                    fileName: a.fileName,
                    kind: a.kind
                }));
                const resp = await fetch(form.dataset.send, {
                    method: "POST",
                    credentials: "same-origin",
                    headers: {
                        "Content-Type": "application/json",
                        ...(token ? { RequestVerificationToken: token } : {})
                    },
                    body: JSON.stringify({
                        message: text,
                        conversationId,
                        currentProjectTagId: config.projectId ? Number(config.projectId) : null,
                        attachments: attachmentsToSend.length > 0 ? attachmentsToSend : null
                    })
                });
                const payload = await resp.json().catch(() => ({}));
                if (!resp.ok) {
                    throw new Error(readField(payload, "errorMessage", "ErrorMessage") || form.dataset.error);
                }
                conversationId = readField(payload, "conversationId", "ConversationId");
                config.onConversationChanged?.(conversationId);
                stagedAttachments = [];
                renderStagedAttachments();
                input.value = "";
                autoResizeTextarea();
                if (!openStream(currentGen)) {
                    await poll(currentGen);
                }
            } catch (err) {
                setBusy(false, false);
                setStatusBanner(err.message || form.dataset.error, true);
            }
        }

        async function loadConversation(targetId) {
            const currentGen = ++generation;
            closeStream();
            clearStreamingBubble();
            renderPendingApprovals([]);
            window.clearTimeout(pollTimer);
            conversationId = targetId || null;
            version = -1;
            config.onConversationChanged?.(conversationId);
            messagesEl.replaceChildren();
            setStatusBanner("", false);
            setBusy(false, false);
            if (conversationId) {
                await poll(currentGen);
            } else {
                syncWelcomeVisibility();
            }
        }

        async function cancel() {
            if (!conversationId || !form.dataset.cancel) return;
            setBusy(true, true);
            const token = getCsrfToken();
            await fetch(`${form.dataset.cancel}?conversationId=${encodeURIComponent(conversationId)}`, {
                method: "POST",
                credentials: "same-origin",
                headers: token ? { RequestVerificationToken: token } : {}
            });
        }

        form.addEventListener("submit", e => {
            e.preventDefault();
            void sendMessage(input.value);
        });

        input.addEventListener("input", autoResizeTextarea);
        input.addEventListener("keydown", e => {
            if (e.key === "Enter" && !e.shiftKey) {
                e.preventDefault();
                void sendMessage(input.value);
            }
        });

        stopBtn?.addEventListener("click", () => void cancel());

        attachBtn?.addEventListener("click", () => fileInput?.click());
        fileInput?.addEventListener("change", () => {
            const file = fileInput.files?.[0];
            if (file) void uploadChatAttachment(file);
        });

        config.rootEl.querySelectorAll("[data-starter-prompt]").forEach(btn => {
            btn.addEventListener("click", () => {
                const prompt = btn.dataset.starterPrompt || btn.textContent || "";
                void sendMessage(prompt);
            });
        });

        autoResizeTextarea();
        syncWelcomeVisibility();

        return {
            sendMessage,
            loadConversation,
            reset: () => void loadConversation(null),
            getConversationId: () => conversationId,
            focusInput: () => input.focus(),
            scrollToBottom
        };
    }

    // 1. Standalone Page (#fmc-agent-page)
    const pageRoot = document.getElementById("fmc-agent-page");
    if (pageRoot) {
        const session = createAgentSession({
            rootEl: pageRoot,
            formEl: document.getElementById("fmc-agent-form"),
            inputEl: document.getElementById("fmc-agent-input"),
            viewportEl: document.getElementById("fmc-agent-viewport"),
            welcomeEl: document.getElementById("fmc-agent-welcome"),
            messagesEl: document.getElementById("fmc-agent-messages"),
            approvalsEl: document.getElementById("fmc-agent-approvals"),
            liveEl: document.getElementById("fmc-agent-live"),
            statusEl: document.getElementById("fmc-agent-status"),
            sendBtn: document.getElementById("fmc-agent-send-btn"),
            stopBtn: document.getElementById("fmc-agent-cancel-btn"),
            attachBtn: document.getElementById("fmc-agent-attach-btn"),
            fileInput: document.getElementById("fmc-agent-file-input"),
            attachmentsEl: document.getElementById("fmc-agent-attachments")
        });
        document.getElementById("fmc-agent-new-btn")?.addEventListener("click", () => {
            session.reset();
            session.focusInput();
        });
        window.setTimeout(() => session.focusInput(), 80);
    }

    // 2. Global Floating Widget (#fmc-assistant-widget)
    const widgetRoot = document.getElementById("fmc-assistant-widget");
    if (widgetRoot) {
        const fab = document.getElementById("fmc-assistant-fab");
        const panel = document.getElementById("fmc-assistant-panel");
        const expandBtn = document.getElementById("fmc-assistant-expand");
        const historyBtn = document.getElementById("fmc-assistant-history-btn");
        const historyBadge = document.getElementById("fmc-assistant-history-badge");
        const historyPopover = document.getElementById("fmc-assistant-history-popover");
        const historyListEl = document.getElementById("fmc-assistant-history-list");
        const historyEmptyEl = document.getElementById("fmc-assistant-history-empty");
        const closeBtn = document.getElementById("fmc-assistant-close");
        const newBtn = document.getElementById("fmc-assistant-new");
        const form = document.getElementById("fmc-assistant-form");

        let isOpen = false;
        let isExpanded = false;
        let historyOpen = false;
        let recentConversations = [];

        function loadSavedState() {
            try {
                const raw = window.sessionStorage.getItem(STORAGE_KEY);
                if (!raw) return { conversationId: null, isOpen: false, isExpanded: false };
                const parsed = JSON.parse(raw);
                return {
                    conversationId: typeof parsed?.conversationId === "string" && parsed.conversationId ? parsed.conversationId : null,
                    isOpen: parsed?.isOpen === true,
                    isExpanded: parsed?.isExpanded === true
                };
            } catch {
                return { conversationId: null, isOpen: false, isExpanded: false };
            }
        }

        function saveState(convId) {
            try {
                window.sessionStorage.setItem(STORAGE_KEY, JSON.stringify({
                    conversationId: convId,
                    isOpen,
                    isExpanded
                }));
            } catch {
                // Ignore storage quota or private mode errors.
            }
        }

        const saved = loadSavedState();

        const session = createAgentSession({
            rootEl: widgetRoot,
            formEl: form,
            inputEl: document.getElementById("fmc-assistant-input"),
            viewportEl: document.getElementById("fmc-assistant-viewport"),
            welcomeEl: document.getElementById("fmc-assistant-welcome"),
            messagesEl: document.getElementById("fmc-assistant-messages"),
            approvalsEl: document.getElementById("fmc-assistant-approvals"),
            liveEl: document.getElementById("fmc-assistant-live"),
            statusEl: document.getElementById("fmc-assistant-status"),
            sendBtn: document.getElementById("fmc-assistant-send"),
            stopBtn: document.getElementById("fmc-assistant-stop"),
            attachBtn: document.getElementById("fmc-assistant-attach-btn"),
            fileInput: document.getElementById("fmc-assistant-file-input"),
            attachmentsEl: document.getElementById("fmc-assistant-attachments"),
            projectId: widgetRoot.dataset.projectId,
            initialConversationId: saved.conversationId,
            onConversationChanged(id) {
                saveState(id);
                renderHistoryList();
            },
            onTurnFinished(wasBusy, state) {
                void refreshConversations();
                if (wasBusy && state === "Completed" && !isOpen) {
                    widgetRoot.classList.add("has-unread");
                }
            }
        });

        function renderHistoryList() {
            if (!historyListEl || !historyEmptyEl) return;
            historyListEl.replaceChildren();
            const count = recentConversations.length;
            const currentId = session.getConversationId();
            if (historyBadge) {
                const show = count > 1 || (count === 1 && !currentId);
                historyBadge.hidden = !show;
                historyBadge.textContent = show ? String(count) : "";
            }
            if (count === 0) {
                historyEmptyEl.hidden = false;
                historyListEl.hidden = true;
                return;
            }
            historyEmptyEl.hidden = true;
            historyListEl.hidden = false;

            for (const item of recentConversations) {
                const itemId = String(readField(item, "conversationId", "ConversationId") || "");
                if (!itemId) continue;
                const isCurrent = currentId && itemId.toLowerCase() === currentId.toLowerCase();

                const row = document.createElement("div");
                row.className = `fmc-assistant-history-item${isCurrent ? " is-current" : ""}`;

                const selectBtn = document.createElement("button");
                selectBtn.type = "button";
                selectBtn.className = "fmc-assistant-history-select";

                const titleEl = document.createElement("div");
                titleEl.className = "fmc-assistant-history-title";
                titleEl.textContent = readField(item, "title", "Title") || form.dataset.historyUntitled || "Conversation";

                const metaEl = document.createElement("div");
                metaEl.className = "fmc-assistant-history-meta";
                if (isCurrent) {
                    const pill = document.createElement("span");
                    pill.className = "fmc-assistant-history-pill";
                    pill.textContent = form.dataset.historyCurrent || "Current";
                    metaEl.appendChild(pill);
                } else if (readField(item, "active", "Active")) {
                    const pill = document.createElement("span");
                    pill.className = "fmc-assistant-history-pill";
                    pill.textContent = form.dataset.historyThinking || "Generating…";
                    metaEl.appendChild(pill);
                }
                const turnsSpan = document.createElement("span");
                const turns = Math.max(1, Number(readField(item, "turnCount", "TurnCount")) || 1);
                turnsSpan.textContent = `${turns} ${form.dataset.turnsLabel || "turns"}`;
                metaEl.appendChild(turnsSpan);

                selectBtn.append(titleEl, metaEl);
                selectBtn.addEventListener("click", async () => {
                    setHistoryOpen(false);
                    await session.loadConversation(itemId);
                    session.focusInput();
                });

                const delBtn = document.createElement("button");
                delBtn.type = "button";
                delBtn.className = "fmc-assistant-history-delete";
                delBtn.title = form.dataset.historyDelete || "Remove conversation";
                delBtn.setAttribute("aria-label", form.dataset.historyDelete || "Remove conversation");
                delBtn.textContent = "×";
                delBtn.addEventListener("click", async e => {
                    e.stopPropagation();
                    const token = form.querySelector("input[name='__RequestVerificationToken']")?.value || "";
                    await fetch(`${form.dataset.delete}?conversationId=${encodeURIComponent(itemId)}`, {
                        method: "POST",
                        credentials: "same-origin",
                        headers: token ? { RequestVerificationToken: token } : {}
                    });
                    if (isCurrent) {
                        session.reset();
                    }
                    await refreshConversations();
                });

                row.append(selectBtn, delBtn);
                historyListEl.appendChild(row);
            }
        }

        async function refreshConversations() {
            if (!form?.dataset.conversations) return;
            try {
                const resp = await fetch(form.dataset.conversations, { credentials: "same-origin", cache: "no-store" });
                if (!resp.ok || resp.redirected) return;
                const payload = await resp.json();
                recentConversations = Array.isArray(readField(payload, "conversations", "Conversations"))
                    ? readField(payload, "conversations", "Conversations")
                    : [];
                renderHistoryList();
            } catch {
                // Non-critical history refresh failure.
            }
        }

        function setHistoryOpen(nextOpen) {
            historyOpen = Boolean(nextOpen);
            if (historyPopover) historyPopover.hidden = !historyOpen;
            historyBtn?.classList.toggle("is-active", historyOpen);
            historyBtn?.setAttribute("aria-expanded", String(historyOpen));
            if (historyOpen) {
                renderHistoryList();
                void refreshConversations();
            }
        }

        function setExpanded(nextExpanded, instant) {
            isExpanded = Boolean(nextExpanded);
            if (instant) widgetRoot.classList.add("no-animate");
            widgetRoot.classList.toggle("is-expanded", isExpanded);
            expandBtn?.classList.toggle("is-active", isExpanded);
            expandBtn?.setAttribute("aria-pressed", String(isExpanded));
            if (instant) {
                window.requestAnimationFrame(() => window.requestAnimationFrame(() => widgetRoot.classList.remove("no-animate")));
            }
            saveState(session.getConversationId());
        }

        function setOpen(nextOpen, options = {}) {
            isOpen = Boolean(nextOpen);
            if (!isOpen) setHistoryOpen(false);
            if (options.instant) widgetRoot.classList.add("no-animate");
            widgetRoot.classList.toggle("is-open", isOpen);
            fab?.setAttribute("aria-expanded", String(isOpen));
            panel?.setAttribute("aria-hidden", String(!isOpen));

            if (isOpen) {
                widgetRoot.classList.remove("has-unread");
                void refreshConversations();
                if (!options.skipFocus && window.matchMedia("(min-width: 768px)").matches) {
                    window.setTimeout(() => session.focusInput(), options.instant ? 0 : 140);
                }
                session.scrollToBottom(true);
            }
            if (options.instant) {
                window.requestAnimationFrame(() => window.requestAnimationFrame(() => widgetRoot.classList.remove("no-animate")));
            }
            saveState(session.getConversationId());
        }

        fab?.addEventListener("click", () => setOpen(!isOpen));
        closeBtn?.addEventListener("click", () => setOpen(false));
        expandBtn?.addEventListener("click", () => setExpanded(!isExpanded, false));
        historyBtn?.addEventListener("click", () => setHistoryOpen(!historyOpen));
        newBtn?.addEventListener("click", () => {
            setHistoryOpen(false);
            session.reset();
            session.focusInput();
        });

        document.addEventListener("keydown", e => {
            if (e.key === "Escape" && isOpen) {
                if (historyOpen) setHistoryOpen(false);
                else setOpen(false);
            }
        });

        // Restore cross-page session state cleanly
        if (saved.isExpanded) setExpanded(true, true);
        if (saved.isOpen) setOpen(true, { instant: true, skipFocus: true });
        if (saved.conversationId) {
            void session.loadConversation(saved.conversationId);
        }
    }
})();
