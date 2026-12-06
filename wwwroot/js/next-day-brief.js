(() => {
    // Feedback on brief items: useful / not useful, and for watch-outs whether they happened. Delegated, because briefs
    // written on this page are inserted after load.
    document.addEventListener("click", async (event) => {
        const button = event.target.closest(".tf-brief-feedback-button, .tf-brief-outcome-button");
        if (!button) return;
        const host = button.closest("[data-brief-feedback]");
        const panel = button.closest("[data-ai-review-panel]");
        if (!host || !panel) return;

        let useful = host.dataset.useful || "";
        let outcome = host.dataset.outcome || "";
        if (button.dataset.usefulValue !== undefined) useful = useful === button.dataset.usefulValue ? "" : button.dataset.usefulValue;
        if (button.dataset.outcomeValue !== undefined) outcome = outcome === button.dataset.outcomeValue ? "" : button.dataset.outcomeValue;

        const body = new FormData();
        body.append("__RequestVerificationToken", panel.querySelector('input[name="__RequestVerificationToken"]')?.value ?? "");
        body.append("runId", host.dataset.runId);
        body.append("item", host.dataset.item);
        body.append("useful", useful);
        body.append("outcome", outcome);
        host.classList.add("is-saving");
        try {
            const response = await fetch(`${panel.dataset.basePath}?handler=Feedback`, { method: "POST", body, headers: { Accept: "application/json" } });
            if (!response.ok) throw new Error(String(response.status));
            host.dataset.useful = useful;
            host.dataset.outcome = outcome;
            host.querySelectorAll("[data-useful-value]").forEach((b) => b.setAttribute("aria-pressed", String(b.dataset.usefulValue === useful)));
            host.querySelectorAll("[data-outcome-value]").forEach((b) => b.setAttribute("aria-pressed", String(b.dataset.outcomeValue === outcome)));
            host.classList.remove("is-error");
        } catch {
            host.classList.add("is-error");
            host.title = "Couldn't save. Try again.";
        } finally {
            host.classList.remove("is-saving");
        }
    });

    // Stat chips show the number behind a cited signal or condition on click or Enter (touch has no hover title).
    document.addEventListener("click", (event) => toggleStat(event.target.closest("[data-brief-stat]")));
    document.addEventListener("keydown", (event) => {
        if (event.key !== "Enter" && event.key !== " ") return;
        const chip = event.target.closest?.("[data-brief-stat]");
        if (!chip) return;
        event.preventDefault();
        toggleStat(chip);
    });

    function toggleStat(chip) {
        if (!chip) return;
        const next = chip.nextElementSibling;
        if (next?.classList.contains("tf-brief-stat-detail")) {
            next.remove();
            return;
        }
        const detail = document.createElement("span");
        detail.className = "tf-brief-stat-detail";
        detail.textContent = chip.dataset.briefStat || chip.title;
        chip.after(detail);
    }
})();
