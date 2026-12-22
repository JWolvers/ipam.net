// Click a pill/chip to copy its text to the clipboard:
// IP chips (.ipchip), site pills (.badge.manual) and MAC/IP code elements (code.copy).
//
// navigator.clipboard only exists in secure contexts (HTTPS / localhost); on a plain
// HTTP LAN address it is missing or rejects — so always fall back to execCommand('copy').
document.addEventListener('click', function (e) {
    var el = e.target.closest('.ipchip, .badge.manual, code.copy');
    if (!el) return;
    var text = el.textContent.trim();
    if (!text) return;

    function flash() {
        el.classList.add('copied');
        setTimeout(function () { el.classList.remove('copied'); }, 900);
    }

    function legacyCopy(t) {
        var ta = document.createElement('textarea');
        ta.value = t;
        ta.setAttribute('readonly', '');
        ta.style.position = 'fixed';
        ta.style.opacity = '0';
        document.body.appendChild(ta);
        ta.focus();
        ta.select();
        ta.setSelectionRange(0, ta.value.length);
        try { document.execCommand('copy'); } catch (err) { }
        document.body.removeChild(ta);
    }

    if (window.isSecureContext && navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(text)
            .then(flash)
            .catch(function () { legacyCopy(text); flash(); });
    } else {
        legacyCopy(text);
        flash();
    }
});
