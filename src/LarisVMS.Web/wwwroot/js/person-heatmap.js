// People > person: the weekday × hour chart of when the person was seen. The server hands over UTC
// times (data-times, Unix seconds); the browser bins them in the viewer's own time zone, so the hours
// are always the viewer's local hours.
(function () {
    var el = document.getElementById('personHeatmap');
    if (!el) return;
    var raw = el.getAttribute('data-times') || '';
    var days = (el.getAttribute('data-days') || 'Sun|Mon|Tue|Wed|Thu|Fri|Sat').split('|');
    var grid = [];
    for (var d = 0; d < 7; d++) { grid.push(new Array(24).fill(0)); }
    var max = 0;
    raw.split(',').forEach(function (s) {
        if (!s) return;
        var t = new Date(Number(s) * 1000);
        var v = ++grid[t.getDay()][t.getHours()];
        if (v > max) max = v;
    });

    var table = document.createElement('table');
    table.className = 'person-heatmap-table';
    var head = document.createElement('tr');
    head.appendChild(document.createElement('th'));
    for (var h = 0; h < 24; h++) {
        var th = document.createElement('th');
        th.textContent = h % 3 === 0 ? String(h) : '';
        th.scope = 'col';
        head.appendChild(th);
    }
    table.appendChild(head);
    // Monday first reads naturally for a week; Sunday last.
    [1, 2, 3, 4, 5, 6, 0].forEach(function (day) {
        var tr = document.createElement('tr');
        var label = document.createElement('th');
        label.scope = 'row';
        label.textContent = days[day];
        tr.appendChild(label);
        for (var hour = 0; hour < 24; hour++) {
            var td = document.createElement('td');
            var n = grid[day][hour];
            td.title = days[day] + ' ' + hour + ':00 · ' + n;
            if (n > 0) td.style.setProperty('--heat', String(0.15 + 0.85 * n / max));
            else td.classList.add('empty');
            tr.appendChild(td);
        }
        table.appendChild(tr);
    });
    el.appendChild(table);
})();
