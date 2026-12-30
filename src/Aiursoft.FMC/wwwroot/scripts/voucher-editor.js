(() => {
    "use strict";

    const addButton = document.getElementById("btn-add-voucher-line");
    const tbody = document.getElementById("voucher-entries-body");
    const rowTemplate = document.getElementById("voucher-entry-row-template");
    if (!addButton || !tbody || !rowTemplate) return;

    function reindexRows() {
        const rows = tbody.querySelectorAll("tr");
        rows.forEach((row, index) => {
            row.querySelectorAll("[name]").forEach(el => {
                if (el.name === "__Invariant" && typeof el.value === "string") {
                    el.value = el.value.replace(/Entries\[\d+\]/g, `Entries[${index}]`);
                } else {
                    el.name = el.name.replace(/Entries\[\d+\]/g, `Entries[${index}]`);
                }
            });
            const removeBtn = row.querySelector("[data-remove-voucher-line]");
            if (removeBtn) {
                removeBtn.disabled = rows.length <= 2;
            }
        });
    }

    addButton.addEventListener("click", () => {
        const index = tbody.querySelectorAll("tr").length;
        const fragment = rowTemplate.content.cloneNode(true);
        fragment.querySelectorAll("[name]").forEach(el => {
            el.name = el.name.replace(/__INDEX__/g, String(index));
        });
        tbody.appendChild(fragment);
        if (window.FmcMoney && typeof window.FmcMoney.init === "function") {
            window.FmcMoney.init(tbody);
        }
        reindexRows();
    });

    tbody.addEventListener("click", event => {
        const btn = event.target.closest("[data-remove-voucher-line]");
        if (!btn) return;
        const rows = tbody.querySelectorAll("tr");
        if (rows.length <= 2) return;
        btn.closest("tr")?.remove();
        reindexRows();
    });

    reindexRows();
})();
