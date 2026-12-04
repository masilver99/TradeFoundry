// Shared tile discovery for report pages. A tile's id is its command-palette anchor:
// tf-command-{closest [id] section}-{slug(title)}, with -2, -3… for repeats on the same page. The same
// function runs on the live page and on a fetched copy of it, so both produce identical ids; custom pages
// use those ids as pin keys. Mirrors CommandPaletteCatalog.Anchor on the server.
(() => {
  "use strict";

  const SELECTOR = [
    ".tf-library-chart",
    ".tf-chart-card",
    ".tf-period-breakdown-card",
    ".tf-metric",
    ".tf-indicator-card",
    ".tf-risk-discipline-score-card",
    ".tf-edge-persistence-score-card"
  ].join(",");

  function slug(value) {
    return String(value || "")
      .normalize("NFD")
      .replace(/[̀-ͯ]/g, "")
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, "-")
      .replace(/^-+|-+$/g, "");
  }

  function titleOf(card) {
    return card.querySelector(".tf-card-title, .tf-indicator-label, .tf-metric-label")?.textContent?.trim() || "";
  }

  // Transcluded tiles on a custom page and anything inside a dialog are never renumbered.
  const isExcluded = card => Boolean(card.closest("[data-custom-page], dialog"));

  function assignIds(root = document) {
    const counts = new Map();
    root.querySelectorAll(SELECTOR).forEach(card => {
      if (isExcluded(card)) return;
      const title = titleOf(card);
      if (!title) return;
      const section = card.parentElement?.closest("[id]")?.id || "overview";
      const base = `tf-command-${slug(section)}-${slug(title)}`;
      const count = (counts.get(base) || 0) + 1;
      counts.set(base, count);
      card.id = count === 1 ? base : `${base}-${count}`;
      card.dataset.commandTarget = "true";
    });
  }

  // How wide a tile is on a custom page. Must be read from the source node: it looks at ancestors.
  function sizeOf(card) {
    if (card.matches(".tf-library-chart-wide") || card.closest(".col-12")) return "wide";
    if (card.matches(".tf-metric, .tf-indicator-card")) return "small";
    return "half";
  }

  window.TradeFoundryTiles = { SELECTOR, slug, titleOf, assignIds, sizeOf, isExcluded };
})();
