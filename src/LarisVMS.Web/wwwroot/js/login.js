// Sign-in page (Areas/Identity/Pages/Account/Login.cshtml).
// - "Remember me" also applies to the Microsoft and Google buttons: each of their forms carries a
//   hidden copy of the box, filled in as it's submitted (ExternalLogin's rememberMe).
// - In the installed app (the phone's home-screen app) the box starts ticked: a phone drops a
//   session cookie whenever the app is closed, so without it every launch would mean signing in.
//   Not when the form comes back after a failed try: the user's own choice is kept then.
// - Clears the start-page flag (App.razor), so signing in lands on the user's start page even in a
//   tab that already went there once.
(function () {
    'use strict';
    try { sessionStorage.removeItem('larisvms.launched'); } catch (e) { /* storage off: nothing to clear */ }

    var box = document.getElementById('Input_RememberMe');
    if (!box) return;

    var installedApp = (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches)
        || window.navigator.standalone === true;
    var form = document.getElementById('account');
    if (installedApp && !(form && form.getAttribute('data-redisplay') === 'true')) box.checked = true;

    Array.prototype.forEach.call(document.querySelectorAll('input[data-remember-mirror]'), function (mirror) {
        mirror.form.addEventListener('submit', function () {
            mirror.value = box.checked ? 'true' : 'false';
        });
    });
})();
