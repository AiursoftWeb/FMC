(() => {
    "use strict";

    const fileInput = document.getElementById("voucher-vault-file-input");
    const pathField = document.getElementById("voucher-vault-storage-path");
    const nameField = document.getElementById("voucher-vault-file-name");
    const saveBtn = document.getElementById("voucher-vault-save-btn");
    if (!fileInput || !pathField || !nameField || !saveBtn) return;

    const fallbackError = fileInput.dataset.uploadFailed || "File upload failed.";

    fileInput.addEventListener("change", async () => {
        const file = fileInput.files?.[0];
        const uploadUrl = fileInput.dataset.uploadUrl;
        if (!file || !uploadUrl) return;

        saveBtn.disabled = true;
        const formData = new FormData();
        formData.append("file", file);
        try {
            const response = await fetch(uploadUrl, {
                method: "POST",
                body: formData,
                credentials: "same-origin"
            });
            if (!response.ok) {
                throw new Error(await response.text() || fallbackError);
            }
            const payload = await response.json();
            pathField.value = payload.Path || payload.path || "";
            nameField.value = file.name;
            saveBtn.disabled = !pathField.value;
        } catch (error) {
            window.alert(error.message || fallbackError);
        }
    });
})();
