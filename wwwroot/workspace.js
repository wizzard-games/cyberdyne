// Browser-only shell behaviour. Documents and drafts stay in the Blazor circuit.
window.workspaceUI = (() => {
    const phone = matchMedia("(max-width:760px)");
    const shell = () => document.querySelector(".mail-shell");
    let collapsed = false;
    let previous;
    function setSidebar(slim) {
        const root = shell();
        if (!root) return;
        if (!phone.matches) collapsed = slim;
        root.classList.toggle("slim", slim);
        const toggle = root.querySelector(".sidebar-toggle");
        toggle.ariaExpanded = String(!slim);
        toggle.ariaLabel = slim ? "Expand sidebar" : "Collapse sidebar";
    }
    function toggle() { setSidebar(!shell().classList.contains("slim")); }
    phone.addEventListener("change", () => setSidebar(phone.matches || collapsed));
    document.addEventListener("click", event => {
        const button = event.target.closest("button,a");
        if (!button || !shell()) return;
        if (button.hash === "#capture-idea") document.getElementById("capture-idea")?.focus();
        if (button.matches("[data-sidebar]")) toggle();
        if (button.matches("[data-expand]")) setSidebar(false);
        if (button.dataset.dialog) document.getElementById(button.dataset.dialog).showModal();
        if (button.hasAttribute("data-dismiss")) button.closest("dialog").close();
        if (button.closest("[popover]")) button.closest("[popover]").hidePopover();
        if (phone.matches && button.matches("a,.tree [data-file],.recent-items button,.wt-filter")) setSidebar(true);
        if (button.hasAttribute("data-copy")) copyFileValue(button);
    });

    let copyTimer;
    async function copyFileValue(button) {
        const status = document.getElementById("copy-status");
        try {
            await navigator.clipboard.writeText(button.dataset.copy);
            status.textContent = "Copied";
        } catch {
            status.textContent = "Clipboard unavailable";
        }
        clearTimeout(copyTimer);
        copyTimer = setTimeout(() => status.textContent = "", 2400);
    }

    function revealCurrent(list) {
        const item = list?.querySelector("[aria-current]");
        if (item && list.clientHeight && list.scrollHeight > list.clientHeight)
            list.scrollTop = item.offsetTop - list.clientHeight / 2;
    }

    document.addEventListener("toggle", event => {
        if (event.newState !== "open") return;
        const panel = event.target;
        if (panel.matches(".desk-popup")) {
            const trigger = document.querySelector(`[popovertarget="${panel.id}"]`).getBoundingClientRect();
            panel.style.left = Math.max(8, trigger.right - panel.offsetWidth) + "px";
            panel.style.top = Math.max(8, Math.min(trigger.bottom + 5, innerHeight - panel.offsetHeight - 8)) + "px";
        }
        revealCurrent(panel.querySelector(".outline-list"));
    }, true);

    function dismissLinkPreview() {
        document.querySelector(".paper .link-popover.open")?.classList.remove("open");
    }

    function previewLink(event) {
        if (event.pointerType === "touch") return;
        const link = event.target.closest(".paper .knowledge-link");
        const card = link?.querySelector(".link-popover");
        if (!card || link.contains(event.relatedTarget)) return;
        dismissLinkPreview();
        link.removeAttribute("title");
        card.setAttribute("aria-hidden", "true");
        card.classList.add("open");
        const paper = link.closest(".paper");
        const bounds = paper.getBoundingClientRect();
        const rect = link.getBoundingClientRect();
        const left = rect.left - bounds.left;
        const below = rect.bottom - bounds.top + 6;
        const above = rect.top - bounds.top - card.offsetHeight - 6;
        const top = below + card.offsetHeight > paper.clientHeight && above >= 0 ? above : below;
        card.style.left = Math.max(12, Math.min(left, paper.clientWidth - card.offsetWidth - 12)) + "px";
        card.style.top = paper.scrollTop + top + "px";
    }
    document.addEventListener("pointerover", previewLink);
    document.addEventListener("focusin", previewLink);

    function syncOutline() {
        const paper = document.querySelector(".desk .paper");
        if (!paper) return;
        const lists = [...document.querySelectorAll(".editor-pane .outline-list")];
        // Blazor can rerender the surrounding shell without replacing the preview.
        const previous = paper.outline;
        if (previous && previous.first === paper.firstElementChild && previous.lists.length === lists.length &&
            lists.every((list, i) => list === previous.lists[i])) return;
        paper.outline = {first: paper.firstElementChild, lists};
        const headings = [...paper.querySelectorAll("h1,h2,h3,h4,h5,h6")];
        let current = -1;
        function update(selected) {
            const bottom = paper.scrollTop > 0 && paper.scrollHeight - paper.scrollTop <= paper.clientHeight + 1;
            const index = selected ?? (bottom ? headings.length - 1 :
                Math.max(0, headings.findLastIndex(h => h.offsetTop <= paper.scrollTop + 40)));
            if (current === index) return;
            current = index;
            for (const list of lists) {
                list.querySelector("[aria-current]")?.removeAttribute("aria-current");
                const item = list.children[index];
                if (!item) continue;
                item.ariaCurrent = "location";
                revealCurrent(list);
            }
        }
        for (const list of lists) {
            list.replaceChildren();
            if (!headings.length) list.textContent = "No headings";
            for (const [index, h] of headings.entries()) {
                const button = document.createElement("button");
                const label = h.cloneNode(true);
                label.querySelectorAll(".link-popover").forEach(node => node.remove());
                button.title = button.textContent = label.textContent.trim() || "Untitled";
                button.style.paddingLeft = (8 + (Number(h.tagName[1])-1)*12) + "px";
                button.onclick = () => {
                    paper.scrollTop = h.offsetTop - 16;
                    update(index);
                    selectedTop = paper.scrollTop;
                    if (matchMedia("(max-width:1120px)").matches)
                        list.closest(".context")?.querySelector(".properties button").click();
                };
                list.append(button);
            }
        }
        let selectedTop;
        paper.onscroll = () => {
            if (paper.scrollTop === selectedTop) return;
            selectedTop = undefined;
            update();
        };
        update();
    }

    document.addEventListener("keydown", event => {
        if (event.key === "Escape") dismissLinkPreview();
        if (!shell() || document.querySelector("dialog[open]")) return;
        if (shell().matches(".diff-shell") && !event.ctrlKey && !event.metaKey && !event.altKey &&
            !event.target.closest("input,textarea,select,[contenteditable]") && ["j","k","v"].includes(event.key)) {
            document.querySelector(`[data-diff-key="${event.key}"]`)?.click();
            return;
        }
        const command = event.ctrlKey || event.metaKey;
        if (command && event.key.toLowerCase() === "b") {
            event.preventDefault(); toggle();
        } else if (command && event.key.toLowerCase() === "s" && shell().matches(".knowledge-shell")) {
            event.preventDefault(); document.querySelector(".editbar .save")?.click();
        } else if (event.key === "/" && !event.target.closest("input,textarea,select,[contenteditable]")) {
            const input = document.querySelector(".find input");
            if (input) {
                event.preventDefault();
                if (!shell().matches(".worktrees-shell")) setSidebar(false);
                input.focus();
            }
        } else if (event.key === "Escape" && phone.matches) setSidebar(true);
    });
    document.addEventListener("pointerdown", e => {
        if (!e.target.matches(".grip")) return;
        const grip=e.target;
        grip.setPointerCapture(e.pointerId);
        grip.onpointermove = move => shell().style.setProperty("--rail-width", Math.min(Math.max(235,move.clientX),380,innerWidth*.34)+"px");
        grip.onlostpointercapture = () => grip.onpointermove = null;
    });
    return {
        syncOutline,
        revealDiff: (list, top) => {
            if (top < list.scrollTop || top + 34 > list.scrollTop + list.clientHeight)
                list.scrollTop = Math.max(0, top - list.clientHeight / 2);
        },
        small: () => matchMedia("(max-width:1120px)").matches,
        load: () => [localStorage.getItem("cyberdyne.spacing") || "",localStorage.getItem("cyberdyne.home") || ""],
        save: (density,key) => {
            localStorage.setItem("cyberdyne.spacing",density);
            localStorage.setItem("cyberdyne.home",key);
        },
        show: id => document.getElementById(id).showModal(),
        dismiss: id => document.getElementById(id).close(),
        sync: url => {
            if (!shell() || url === previous) return;
            previous = url;
            if (location.hash === "#capture-idea") document.getElementById("capture-idea")?.focus();
            setSidebar(phone.matches || collapsed);
            document.querySelector(".tree .active")?.scrollIntoView({block:"nearest"});
            document.querySelector(".file-tabs .active")?.scrollIntoView({inline:"nearest",block:"nearest"});
        }
    };
})();

// Measure the rendered Markdown, including wrapping, images and initially closed folds.
customElements.define("task-description", class extends HTMLElement {
    connectedCallback() {
        // Blazor attaches the custom element before inserting its children.
        this.frame = requestAnimationFrame(() => this.measure());
    }
    measure() {
        const body = this.querySelector(".task-markdown");
        const toggle = this.lastElementChild;
        if (!body || !toggle) return;
        this.observer = new ResizeObserver(() => {
            toggle.hidden = body.scrollHeight <= parseFloat(getComputedStyle(this).getPropertyValue("--preview-height"));
        });
        this.observer.observe(body);
        toggle.onclick = () => {
            const expanded = this.toggleAttribute("expanded");
            if (!expanded) this.scrollIntoView({block:"nearest"});
            toggle.setAttribute("aria-expanded", String(expanded));
            toggle.textContent = expanded ? "Show less" : "Show full description";
        };
    }
    disconnectedCallback() {
        cancelAnimationFrame(this.frame);
        this.observer?.disconnect();
    }
});
