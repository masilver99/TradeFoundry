(() => {
  // Share composer: live per-platform length counts, and the copy buttons for posting by hand.
  const page = document.querySelector("[data-share-page]");
  if (!page) return;

  const linkPattern = /https?:\/\/\S+/g;
  const segmenter = typeof Intl !== "undefined" && Intl.Segmenter ? new Intl.Segmenter(undefined, { granularity: "grapheme" }) : null;
  const graphemes = (text) => (segmenter ? [...segmenter.segment(text)].map((part) => part.segment) : [...text]);

  // Mirrors SocialShareService.Count: X weighs most non-Latin characters as two and links as 23; Mastodon counts links as 23.
  const count = (platform, text) => {
    const links = text.match(linkPattern) || [];
    const rest = text.replace(linkPattern, "");
    if (platform === "x") {
      const weight = (element) => {
        const code = element.codePointAt(0);
        return code <= 4351 || (code >= 8192 && code <= 8205) || (code >= 8208 && code <= 8223) || (code >= 8242 && code <= 8247) ? 1 : 2;
      };
      return graphemes(rest).reduce((sum, element) => sum + weight(element), 0) + links.length * 23;
    }
    if (platform === "mastodon") return [...rest].length + links.length * 23;
    return graphemes(text).length;
  };

  const form = page.querySelector("[data-share-form]");
  if (form) {
    const header = form.querySelector("[data-share-header]");
    const commentary = form.querySelector("[data-share-commentary]");
    const link = form.querySelector("[data-share-link]")?.getAttribute("data-share-link") || "";
    const update = () => {
      for (const row of form.querySelectorAll("[data-share-platform]")) {
        const platform = row.getAttribute("data-share-platform");
        const max = Number(row.getAttribute("data-max")) || 500;
        const withLink = row.querySelector("[data-share-link-toggle]")?.checked && link;
        const body = commentary.value.trim();
        const text = [header.value.trim(), body, withLink ? link : ""].filter(Boolean).join("\n\n");
        const length = count(platform, text);
        const output = row.querySelector("[data-share-count]");
        output.textContent = length <= max ? `${length} / ${max}` : `${length} / ${max} · commentary will be shortened`;
        output.classList.toggle("text-warning", length > max);
        row.classList.toggle("is-off", !row.querySelector("[data-share-platform-toggle]").checked);
      }
    };
    form.addEventListener("input", update);
    form.addEventListener("change", update);
    update();
  }

  const status = (item, message) => {
    const output = item.querySelector("[data-share-copy-status]");
    if (output) output.textContent = message;
  };

  for (const item of page.querySelectorAll("[data-share-pending]")) {
    item.querySelector("[data-share-copy-text]")?.addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText(item.querySelector("[data-share-text]").textContent);
        status(item, "Text copied.");
      } catch {
        status(item, "Copying isn't allowed here. Select the text and copy it.");
      }
    });
    const imageButton = item.querySelector("[data-share-copy-image]");
    imageButton?.addEventListener("click", async () => {
      const url = imageButton.getAttribute("data-share-copy-image");
      try {
        if (typeof ClipboardItem !== "function" || !navigator.clipboard?.write) throw new Error("unsupported");
        // The promise keeps the click's permission while the image downloads.
        const blob = fetch(url, { credentials: "same-origin" }).then((response) => {
          if (!response.ok) throw new Error("download");
          return response.blob();
        });
        await navigator.clipboard.write([new ClipboardItem({ "image/png": blob })]);
        status(item, "Image copied. Paste it into the post.");
      } catch {
        window.open(url, "_blank", "noopener");
        status(item, "This browser can't copy images. The image opened in a new tab: copy or save it from there.");
      }
    });
  }
})();
