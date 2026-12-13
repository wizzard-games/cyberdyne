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
        if (button.matches("[data-sidebar]")) toggle();
        if (button.matches("[data-expand]")) setSidebar(false);
        if (button.dataset.dialog) document.getElementById(button.dataset.dialog).showModal();
        if (button.hasAttribute("data-dismiss")) button.closest("dialog").close();
        if (button.closest("[popover]")) button.closest("[popover]").hidePopover();
        if (phone.matches && button.matches("a,.tree [data-file],.recent-items button")) setSidebar(true);
        if (button.dataset.heading) {
            const heading = [...document.querySelectorAll(".paper :is(h1,h2,h3)")].find(h => h.textContent.trim() === button.dataset.heading);
            heading?.scrollIntoView({block:"start"});
        }
    });
    document.addEventListener("input", e => {
        if(e.target.matches(".knowledge-shell .find input")) setSidebar(false);
    });
    document.addEventListener("keydown", event => {
        if (!shell() || document.querySelector("dialog[open]")) return;
        const command = event.ctrlKey || event.metaKey;
        if (command && event.key.toLowerCase() === "b") {
            event.preventDefault(); toggle();
        } else if (command && event.key.toLowerCase() === "s" && shell().matches(".knowledge-shell")) {
            event.preventDefault(); document.querySelector(".editbar .save")?.click();
        } else if (event.key === "/" && !event.target.closest("input,textarea,select,[contenteditable]")) {
            event.preventDefault(); document.querySelector(".find input")?.focus();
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
            setSidebar(phone.matches || collapsed);
            document.querySelector(".tree .active")?.scrollIntoView({block:"nearest"});
            document.querySelector(".file-tabs .active")?.scrollIntoView({inline:"nearest",block:"nearest"});
        }
    };
})();
