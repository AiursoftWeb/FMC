(() => {
    "use strict";

    const addButton = document.getElementById("btn-add-voucher-line");
    const tbody = document.getElementById("voucher-entries-body");
    const rowTemplate = document.getElementById("voucher-entry-row-template");
    if (!addButton || !tbody || !rowTemplate) return;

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
    });
})();
