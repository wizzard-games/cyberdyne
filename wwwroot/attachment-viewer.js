// Attachment viewer for the task inspector (see wiki/specs/design-sign-off.md).
// The page renders one <dialog data-attachment-viewer> per selected Task, with a strip of thumbnails
// that carry each image's url, file name, role and "what to judge" line. While the Task awaits review,
// a comment becomes a "[file] text" line in the review form's note (#task-review-feedback), and the
// viewer's decision buttons submit that form. The handlers are delegated, so they survive enhanced navigation.
(() => {
    const viewer = () => document.querySelector("[data-attachment-viewer]");
    const thumbs = dialog => [...dialog.querySelectorAll("[data-viewer-goto]")];
    const feedback = () => document.getElementById("task-review-feedback");

    // A comment is a note line that starts with "[<file name of an image in the strip>] ".
    function comments(dialog) {
        const box = feedback();
        if (!box) {
            return [];
        }

        const files = thumbs(dialog).map(thumb => thumb.dataset.file);
        return box.value.split("\n")
            .map(line => ({ file: files.find(file => line.startsWith(`[${file}] `)), line }))
            .filter(comment => comment.file !== undefined);
    }

    function show(dialog, index) {
        const items = thumbs(dialog);
        if (items.length === 0) {
            return;
        }

        const current = (index + items.length) % items.length;
        const item = items[current];
        dialog.dataset.index = String(current);
        dialog.querySelector("[data-viewer-image]").src = item.dataset.src;
        dialog.querySelector("[data-viewer-image]").alt = item.dataset.file;
        dialog.querySelector("[data-viewer-original]").href = item.dataset.src;
        dialog.querySelector("[data-viewer-file]").textContent = item.dataset.file;
        const role = dialog.querySelector("[data-viewer-role]");
        role.textContent = item.dataset.role;
        role.className = `role-chip ${item.dataset.role}`;
        dialog.querySelector("[data-viewer-judge]").textContent = item.dataset.judge || "No description.";
        dialog.querySelector("[data-viewer-counter]").textContent = `image ${current + 1} of ${items.length}`;
        items.forEach((thumb, i) => thumb.classList.toggle("active", i === current));
        renderComments(dialog);
    }

    function renderComments(dialog) {
        const list = dialog.querySelector("[data-viewer-comments]");
        if (!list) {
            return;
        }

        const all = comments(dialog);
        list.replaceChildren(...all.map(comment => {
            const row = document.createElement("div");
            row.textContent = comment.line;
            return row;
        }));
        const commented = new Set(all.map(comment => comment.file));
        thumbs(dialog).forEach(thumb => thumb.classList.toggle("commented", commented.has(thumb.dataset.file)));
        const count = dialog.querySelector("[data-viewer-comment-count]");
        count.classList.remove("warn");
        count.textContent = all.length === 0
            ? "No comments yet. Request changes needs at least one."
            : `${all.length} comment${all.length === 1 ? "" : "s"}. They go into the note, with the file name in front.`;
    }

    document.addEventListener("click", event => {
        const open = event.target.closest("[data-viewer-open]");
        const dialog = viewer();
        if (open && dialog) {
            event.preventDefault();
            dialog.showModal();
            show(dialog, Number(open.dataset.viewerOpen) || 0);
            return;
        }

        if (!dialog || !dialog.open) {
            return;
        }

        const step = event.target.closest("[data-viewer-step]");
        const go = event.target.closest("[data-viewer-goto]");
        if (step) {
            show(dialog, Number(dialog.dataset.index) + Number(step.dataset.viewerStep));
        } else if (go) {
            show(dialog, Number(go.dataset.viewerGoto));
        } else if (event.target.closest("[data-viewer-close]")) {
            dialog.close();
        } else if (event.target.closest("[data-viewer-add-comment]")) {
            const input = dialog.querySelector("[data-viewer-comment]");
            const box = feedback();
            const text = input.value.trim().replace(/\s*\n\s*/g, " ");
            if (!text || !box) {
                return;
            }

            const file = thumbs(dialog)[Number(dialog.dataset.index)].dataset.file;
            box.value = (box.value.trim() ? `${box.value.trim()}\n` : "") + `[${file}] ${text}`;
            input.value = "";
            renderComments(dialog);
        }
    });

    document.addEventListener("keydown", event => {
        const dialog = viewer();
        if (!dialog?.open || event.target.closest("textarea, input")) {
            return;
        }

        if (event.key === "ArrowLeft" || event.key === "ArrowRight") {
            event.preventDefault();
            show(dialog, Number(dialog.dataset.index) + (event.key === "ArrowLeft" ? -1 : 1));
        }
    });

    // Request changes needs a note: say so in the viewer instead of a 400 from the server.
    document.addEventListener("submit", event => {
        const form = event.target.closest("[data-review-form]");
        if (!form || event.submitter?.value !== "reject" || feedback()?.value.trim()) {
            return;
        }

        event.preventDefault();
        const dialog = viewer();
        const count = dialog?.open ? dialog.querySelector("[data-viewer-comment-count]") : null;
        if (count) {
            count.textContent = "Add a comment first: Request changes needs a note.";
            count.classList.add("warn");
        } else {
            feedback().focus();
            feedback().placeholder = "Request changes needs a note.";
        }
    });
})();
