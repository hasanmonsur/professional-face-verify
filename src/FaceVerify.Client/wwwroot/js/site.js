(function () {
    "use strict";

    document.addEventListener("click", function (event) {
        var target = event.target.closest("[data-confirm]");
        if (!target) {
            return;
        }

        var message = target.getAttribute("data-confirm");
        if (message && !window.confirm(message)) {
            event.preventDefault();
            event.stopPropagation();
        }
    });

    function showSelectedFiles(input) {
        var hint = input.parentElement.querySelector("[data-file-hint]");
        if (!hint) {
            return;
        }

        var names = Array.prototype.map.call(input.files || [], function (file) {
            return file.name;
        });

        hint.textContent = names.length
            ? names.join(", ")
            : "PNG, JPEG, or WebP · 1 KiB–4 MiB each";
    }

    document.querySelectorAll("input[type=file][data-file-input]").forEach(function (input) {
        input.addEventListener("change", function () {
            showSelectedFiles(input);
        });
    });
})();
