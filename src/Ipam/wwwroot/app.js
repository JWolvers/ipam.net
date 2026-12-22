// Click a pill/chip to copy its text to the clipboard:
// IP chips (.ipchip), site pills (.badge.manual) and MAC/IP code elements (code.copy).
document.addEventListener('click', function (e) {
    var el = e.target.closest('.ipchip, .badge.manual, code.copy');
    if (!el) return;
    var text = el.textContent.trim();
    if (!text) return;
    if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(text).then(function () {
            el.classList.add('copied');
            setTimeout(function () { el.classList.remove('copied'); }, 900);
        }).catch(function () { });
    }
});
