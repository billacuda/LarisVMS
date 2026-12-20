// Start page (Services/StartPage.cs): at the start of a visit, "/" goes to the page the user chose
// on Account > Preferences, one for a browser and one for the installed phone app. Loaded in <head>
// on every page, before anything is drawn. App.razor puts the two targets in
// <meta name="larisvms-start"> on "/" only, for a signed-in user.
//
// "The start of a visit" is: no page of this tab has run this script yet (sessionStorage flag), and
// the visitor didn't come from another page of this site, except the sign-in pages, which count as
// a start (login.js also clears the flag). So clicking Dashboard later shows the Dashboard.
(function () {
    'use strict';
    var FLAG = 'larisvms.launched';
    var started;
    try { started = sessionStorage.getItem(FLAG) === '1'; sessionStorage.setItem(FLAG, '1'); }
    catch (e) { return; } // storage off: never redirect, so the Dashboard can't become unreachable

    if (started || location.pathname !== '/' || location.search || location.hash) return;
    var meta = document.querySelector('meta[name="larisvms-start"]');
    if (!meta) return;

    if (document.referrer) {
        try {
            var from = new URL(document.referrer);
            if (from.origin === location.origin && from.pathname.toLowerCase().indexOf('/identity/account/') !== 0) return;
        } catch (e) { /* unreadable referrer: treat as coming from elsewhere */ }
    }

    var installedApp = (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches)
        || window.navigator.standalone === true;
    var target = meta.getAttribute(installedApp ? 'data-app' : 'data-browser');
    // Only a page of this site.
    if (target && target !== '/' && target.charAt(0) === '/' && target.charAt(1) !== '/' && target.charAt(1) !== '\\') {
        location.replace(target);
    }
})();
