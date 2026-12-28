(() => {
    "use strict";

    const dialog = document.getElementById("fmc-attachment-preview-dialog");
    const frame = dialog?.querySelector("[data-fmc-preview-frame]");
    const title = dialog?.querySelector("#fmc-attachment-preview-title");
    const loc = document.getElementById("fmc-attachment-preview-loc")?.dataset ?? {};
    if (!dialog || !frame || !title) return;

    let currentObjectUrl;
    const clearPreview = () => {
        frame.src = "about:blank";
        if (currentObjectUrl) URL.revokeObjectURL(currentObjectUrl);
        currentObjectUrl = undefined;
    };

    document.addEventListener("click", async event => {
        const button = event.target.closest("[data-fmc-preview-url]");
        if (!button) return;
        const url = button.dataset.fmcPreviewUrl;
        if (!url) return;

        title.textContent = button.dataset.fmcPreviewTitle || loc.fallbackTitle || "Attachment Preview";
        let response;
        try {
            response = await fetch(url, { credentials: "same-origin", cache: "no-store" });
            const contentType = response.headers.get("content-type")?.split(";")[0]?.toLowerCase() ?? "";
            if (!response.ok || !["application/pdf", "image/png", "image/jpeg", "image/webp"].includes(contentType)) {
                throw new Error(loc.unavailable || "The original file is unavailable or cannot be previewed inline.");
            }
        } catch (error) {
            window.alert(error.message || loc.failed || "The original file could not be previewed.");
            return;
        }

        clearPreview();
        currentObjectUrl = URL.createObjectURL(await response.blob());
        frame.src = currentObjectUrl;
        if (typeof dialog.showModal === "function") {
            dialog.showModal();
        } else {
            clearPreview();
            window.open(url, "_blank", "noopener");
        }
    });

    dialog.querySelector("[data-fmc-preview-close]")?.addEventListener("click", () => dialog.close());
    dialog.addEventListener("close", clearPreview);
})();
