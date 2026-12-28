(() => {
    "use strict";

    function readField(obj, camel, pascal) {
        if (!obj) return undefined;
        return obj[camel] !== undefined ? obj[camel] : obj[pascal];
    }

    function createAgentClient(config) {
        let conversationId = null;
        let pollTimer = null;

        function clearPoll() {
            if (pollTimer) {
                window.clearTimeout(pollTimer);
                pollTimer = null;
            }
        }

        function renderMessages(messages) {
            config.messagesEl.replaceChildren();
            for (const msg of messages || []) {
                const role = readField(msg, "role", "Role") || "";
                const content = readField(msg, "content", "Content") || "";
                const traces = readField(msg, "toolTraces", "ToolTraces");

                const bubble = document.createElement("div");
                bubble.className = `fmc-assistant-bubble ${role === "user" ? "fmc-assistant-bubble-user" : "fmc-assistant-bubble-assistant"}`;
                bubble.textContent = content;

                if (Array.isArray(traces) && traces.length > 0) {
                    const toolsDiv = document.createElement("div");
                    toolsDiv.className = "fmc-assistant-tools";
                    const names = [...new Set(traces.map(t => readField(t, "toolName", "ToolName")).filter(Boolean))];
                    if (names.length > 0) {
                        toolsDiv.textContent = `${config.toolsPrefix}: ${names.join(", ")}`;
                        bubble.appendChild(toolsDiv);
                    }
                }
                config.messagesEl.appendChild(bubble);
            }
            config.messagesEl.scrollTop = config.messagesEl.scrollHeight;
        }

        async function poll() {
            if (!conversationId) return;
            try {
                const resp = await fetch(`${config.statusUrl}?conversationId=${encodeURIComponent(conversationId)}`, {
                    credentials: "same-origin",
                    cache: "no-store"
                });
                if (!resp.ok) throw new Error(config.errorText);
                const data = await resp.json();
                renderMessages(readField(data, "messages", "Messages"));

                const state = readField(data, "state", "State");
                const activeTools = readField(data, "activeTools", "ActiveTools");
                if (state === "Running") {
                    const lastTool = Array.isArray(activeTools) && activeTools.length > 0
                        ? readField(activeTools[activeTools.length - 1], "toolName", "ToolName")
                        : null;
                    const suffix = lastTool ? ` (${lastTool})` : "";
                    config.statusEl.textContent = `${config.thinkingText}${suffix}`;
                    pollTimer = window.setTimeout(poll, 700);
                    return;
                }

                config.setBusy(false);
                config.statusEl.textContent = readField(data, "errorMessage", "ErrorMessage") || "";
            } catch (err) {
                config.setBusy(false);
                config.statusEl.textContent = err.message || config.errorText;
            }
        }

        async function sendMessage(text) {
            const token = config.formEl.querySelector("input[name='__RequestVerificationToken']")?.value;
            if (!text.trim()) return;
            config.setBusy(true);
            config.statusEl.textContent = config.thinkingText;

            try {
                const resp = await fetch(config.sendUrl, {
                    method: "POST",
                    credentials: "same-origin",
                    headers: {
                        "Content-Type": "application/json",
                        ...(token ? { "RequestVerificationToken": token } : {})
                    },
                    body: JSON.stringify({
                        message: text.trim(),
                        conversationId,
                        currentProjectTagId: config.projectId ? Number(config.projectId) : null
                    })
                });
                const payload = await resp.json().catch(() => ({}));
                if (!resp.ok) {
                    throw new Error(readField(payload, "errorMessage", "ErrorMessage") || config.errorText);
                }
                conversationId = readField(payload, "conversationId", "ConversationId");
                config.inputEl.value = "";
                await poll();
            } catch (err) {
                config.setBusy(false);
                config.statusEl.textContent = err.message || config.errorText;
            }
        }

        function reset() {
            clearPoll();
            conversationId = null;
            config.messagesEl.replaceChildren();
            config.statusEl.textContent = "";
            config.setBusy(false);
        }

        async function cancel() {
            if (!conversationId || !config.cancelUrl) return;
            const token = config.formEl.querySelector("input[name='__RequestVerificationToken']")?.value;
            await fetch(`${config.cancelUrl}?conversationId=${encodeURIComponent(conversationId)}`, {
                method: "POST",
                credentials: "same-origin",
                headers: token ? { "RequestVerificationToken": token } : {}
            });
        }

        config.formEl.addEventListener("submit", e => {
            e.preventDefault();
            sendMessage(config.inputEl.value);
        });

        config.inputEl.addEventListener("keydown", e => {
            if (e.key === "Enter" && !e.shiftKey) {
                e.preventDefault();
                sendMessage(config.inputEl.value);
            }
        });

        return { reset, cancel };
    }

    // 1. Standalone Agent Page
    const pageRoot = document.getElementById("fmc-agent-page");
    if (pageRoot) {
        const sendBtn = document.getElementById("fmc-agent-send-btn");
        const cancelBtn = document.getElementById("fmc-agent-cancel-btn");
        const client = createAgentClient({
            sendUrl: pageRoot.dataset.send,
            statusUrl: pageRoot.dataset.status,
            cancelUrl: pageRoot.dataset.cancel,
            thinkingText: pageRoot.dataset.thinking || "Thinking…",
            toolsPrefix: pageRoot.dataset.toolsPrefix || "Tools",
            errorText: pageRoot.dataset.error || "Request failed.",
            formEl: document.getElementById("fmc-agent-form"),
            inputEl: document.getElementById("fmc-agent-input"),
            messagesEl: document.getElementById("fmc-agent-messages"),
            statusEl: document.getElementById("fmc-agent-status"),
            setBusy(busy) {
                if (sendBtn) sendBtn.disabled = busy;
                if (cancelBtn) cancelBtn.classList.toggle("d-none", !busy);
            }
        });
        document.getElementById("fmc-agent-new-btn")?.addEventListener("click", () => client.reset());
        cancelBtn?.addEventListener("click", () => client.cancel());
    }

    // 2. Global Floating Widget
    const widgetRoot = document.getElementById("fmc-assistant-widget");
    if (widgetRoot) {
        const fab = document.getElementById("fmc-assistant-fab");
        const panel = document.getElementById("fmc-assistant-panel");
        const closeBtn = document.getElementById("fmc-assistant-close");
        const newBtn = document.getElementById("fmc-assistant-new");
        const sendBtn = document.getElementById("fmc-assistant-send");

        const setOpen = open => {
            widgetRoot.classList.toggle("is-open", open);
            fab?.setAttribute("aria-expanded", String(open));
            panel?.setAttribute("aria-hidden", String(!open));
        };

        fab?.addEventListener("click", () => setOpen(!widgetRoot.classList.contains("is-open")));
        closeBtn?.addEventListener("click", () => setOpen(false));

        const client = createAgentClient({
            sendUrl: widgetRoot.dataset.send,
            statusUrl: widgetRoot.dataset.status,
            cancelUrl: widgetRoot.dataset.cancel,
            projectId: widgetRoot.dataset.projectId,
            thinkingText: widgetRoot.dataset.thinking || "Thinking…",
            toolsPrefix: widgetRoot.dataset.toolsPrefix || "Tools",
            errorText: widgetRoot.dataset.error || "Request failed.",
            formEl: document.getElementById("fmc-assistant-form"),
            inputEl: document.getElementById("fmc-assistant-input"),
            messagesEl: document.getElementById("fmc-assistant-messages"),
            statusEl: document.getElementById("fmc-assistant-status"),
            setBusy(busy) {
                if (sendBtn) sendBtn.disabled = busy;
            }
        });
        newBtn?.addEventListener("click", () => client.reset());
    }
})();
