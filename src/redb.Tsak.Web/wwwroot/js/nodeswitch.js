(function () {
    'use strict';

    // Keys of the node switcher (Components/Shared/NodeSwitcher.razor), outside any input: n opens the list,
    // [ and ] go to the previous and next node of the group. Typing into a field is never taken.
    var target = null;

    function typing(el) {
        if (!el) return false;
        var tag = el.tagName;
        return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || el.isContentEditable;
    }

    function onKey(e) {
        if (!target || e.ctrlKey || e.metaKey || e.altKey || typing(e.target)) return;
        if (e.key === 'n' || e.key === '[' || e.key === ']') {
            e.preventDefault();
            target.invokeMethodAsync('OnShortcut', e.key);
        }
    }

    window.tsakNodeSwitch = {
        attach: function (dotNetRef) {
            target = dotNetRef;
            document.removeEventListener('keydown', onKey);
            document.addEventListener('keydown', onKey);
        },
        detach: function () {
            target = null;
            document.removeEventListener('keydown', onKey);
        }
    };
})();
