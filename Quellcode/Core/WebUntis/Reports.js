/* Interacts with the report form exposed by the signed-in school. */
function reportCommand(request) {
    if (location.origin !== request.origin) return { stage: "external" };
    const clean = text => String(text ?? "").replace(/\s+/g, " ").trim();
    const visible = element => !!element && !element.hidden && element.getClientRects().length > 0;
    const frameSelector = request.mobile === true ? 'iframe' : 'iframe#embedded-webuntis,iframe[src*="/embedded.do"]';
    const frames = [...document.querySelectorAll(frameSelector)].filter(frame => visible(frame) && frame.contentDocument);
    const documents = [document, ...frames.map(frame => frame.contentDocument)];
    const exportHost = document.documentElement;
    const activeExport = exportHost?.untisAuswertungExport;
    const editor = exportHost?.fehlzeitenMxAbsenceEditor;

    function reportNotices() {
        return documents.flatMap(doc => [...doc.querySelectorAll('[role="alert"]')].filter(visible));
    }
    function csvLinks(notices) {
        const links = new Set();
        for (const notice of notices) {
            for (const link of notice.querySelectorAll('a[href]')) {
                if (!visible(link)) continue;
                let url;
                try { url = new URL(link.href); }
                catch { continue; }
                if (url.origin === request.origin && !url.username && !url.password &&
                    url.pathname.toLowerCase() === "/webuntis/reports.do" &&
                    url.searchParams.get("format")?.toLowerCase() === "csv" &&
                    url.searchParams.get("msgId") && url.searchParams.has("get") && url.searchParams.has("name")) {
                    links.add(url.href);
                }
            }
        }
        return links;
    }
    const emptyNotices = notices => notices.map(notice => clean(notice.innerText || notice.textContent))
        .filter(message => message.length <= 300 &&
            !/keine berechtigung|kein zugriff|nicht berechtigt/i.test(message) &&
            /\b(?:keine\s+(?:daten|einträge|ergebnisse|fehlzeiten|abwesenheiten|anwesenheiten|verspätungen)|no\s+(?:data|results))\b/i.test(message));
    if (request.action === "exportStatus") {
        if (activeExport?.id !== request.exportId) return {};
        if (!activeExport.clicked) return { exportPrepared: true, exportClicked: false };
        const notices = reportNotices();
        const links = [...csvLinks(notices)].filter(url => !activeExport.previousLinks.has(url) &&
            (!activeExport.expectedReportName || new URL(url).searchParams.get('name')?.startsWith(activeExport.expectedReportName)));
        return {
            exportPrepared: true,
            exportClicked: activeExport.clicked,
            csvUrl: links.length === 1 ? links[0] : null,
            ambiguousCsvLinks: links.length > 1,
            emptyReport: emptyNotices(notices).some(message => !activeExport.previousEmptyNotices.has(message))
        };
    }
    if (request.action === "clearExport") {
        if (activeExport?.id === request.exportId) delete exportHost.untisAuswertungExport;
        return {};
    }

    const loginForm = doc => [...doc.querySelectorAll('input[type="password"]')].find(visible);
    if (request.mobileLogin === true) fitMobileLogin(documents.map(loginForm).find(Boolean));
    if (request.openBrowserLogin === true && !documents.some(loginForm)) {
        const action = browserLoginAction();
        if (action) {
            const target = pointerTarget(action, "nearest");
            return { stage: "browserWelcome", browserLoginX: target?.x, browserLoginY: target?.y };
        }
    }
    const loginRoute = request.mobile === true && /^\/WebUntis\/?$/i.test(location.pathname) &&
        /^#\/basic\/login(?:[/?]|$)/i.test(location.hash);
    const globalYears = [...document.querySelectorAll('.global-school-year-selection-container .ant-select-selector')];
    const yearLabel = node => /^(\d{4})\s*\/\s*\d{4}$/.exec(clean(node?.getAttribute('title') || node?.textContent))?.[1];
    function topTarget(node) {
        if (!visible(node)) return null;
        const box = node.getBoundingClientRect();
        const x = box.left + box.width / 2;
        const y = box.top + box.height / 2;
        return node.contains(document.elementFromPoint(x, y)) ? { x, y } : null;
    }
    const activeYearSelector = globalYears.find(node => topTarget(node));
    const globalYear = yearLabel(activeYearSelector?.querySelector('.ant-select-selection-item')) ??
        globalYears.filter(visible).map(node => yearLabel(node.querySelector('.ant-select-selection-item'))).find(Boolean);
    if (request.action === 'globalSchoolYear') {
        if (documents.some(loginForm)) return { stage: 'login' };
        const state = { globalYear };
        if (globalYear === String(request.targetSchoolYear)) return state;
        const menu = [...document.querySelectorAll('.ant-select-dropdown:not(.ant-select-dropdown-hidden)')]
            .filter(visible).find(node => [...node.querySelectorAll('.ant-select-item-option')].some(yearLabel));
        if (menu) {
            const entries = [...menu.querySelectorAll('.ant-select-item-option')].filter(visible);
            const years = entries.map(yearLabel).filter(Boolean);
            const option = entries.find(node => yearLabel(node) === String(request.targetSchoolYear));
            if (!option || option.getAttribute('aria-disabled') === 'true' || option.classList.contains('ant-select-item-option-disabled'))
                return { ...state, globalYearUnavailable: years.length > 0 };
            option.scrollIntoView({ block: 'nearest', inline: 'nearest' });
            const target = topTarget(option);
            return { ...state, globalYearOption: true, schoolYearX: target?.x, schoolYearY: target?.y };
        }
        const target = topTarget(activeYearSelector);
        return { ...state, schoolYearX: target?.x, schoolYearY: target?.y };
    }
    if (["openPeriods", "nextOpenPeriods", "openPeriodAction"].includes(request.action)) {
        if (documents.some(loginForm) || loginRoute) return { stage: "login" };
        if (location.pathname.replace(/\/$/, "") !== "/open-periods") return {};
        if (globalYear && globalYear !== String(request.targetSchoolYear)) return { stage: "wrongYear" };
        return { ...readOpenPeriods(), globalYear };
    }
    if (["openPeriodForm", "fillOpenPeriodContent", "submitOpenPeriodForm"].includes(request.action)) {
        if (documents.some(loginForm) || loginRoute) return { stage: "login" };
        if (globalYear && globalYear !== String(request.targetSchoolYear)) return { stage: "wrongYear" };
        if (request.periodAction === "Content") return openPeriodTeachingForm();
        if (request.periodAction === "Attendance") return openPeriodAttendanceForm();
        return {};
    }
    if (request.action === 'schoolPeriods') {
        if (documents.some(loginForm)) return { stage: 'login' };
        if (location.pathname !== '/timetable/my-teacher') return {};
        if (globalYear && globalYear !== String(request.targetSchoolYear)) return { stage: 'wrongYear' };
        const times = [...document.querySelectorAll('.timetable-grid-slots-container .timetable-grid-slot-time--time-value')]
            .map(node => clean(node.textContent));
        if (times.length === 0 || times.length % 2 !== 0 || times.some(time => !/^\d{2}:\d{2}$/.test(time))) return {};
        const periods = [];
        for (let i = 0; i < times.length; i += 2) {
            if (times[i] >= times[i + 1] || (i > 0 && times[i] < times[i - 1])) return {};
            periods.push({ number: i / 2 + 1, start: times[i], end: times[i + 1] });
        }
        return { periods };
    }

    function readOpenPeriods() {
        const captions = ["Datum", "Klasse", "Fach", "Abwesenheitskontrolle", "Lehrstoff"];
        for (const table of [...document.querySelectorAll("table")].filter(visible)) {
            const headers = [...table.querySelectorAll("thead th")].map(cell => clean(cell.innerText));
            const [date, className, subject, attendance, content] = captions.map(caption => headers.indexOf(caption));
            if ([date, className, subject, attendance, content].includes(-1)) continue;

            const wrapper = table.closest(".ant-table-wrapper") ?? table;
            const loadingArea = wrapper.closest(".ant-spin-nested-loading") ?? wrapper;
            if (loadingArea.matches('[aria-busy="true"]') ||
                loadingArea.querySelector('.ant-spin-spinning,[aria-busy="true"]')) return {};
            const pagination = wrapper.querySelector(".ant-pagination");
            const active = pagination?.querySelector(".ant-pagination-item-active");
            const number = active ? Number(clean(active.innerText)) : 1;
            const next = pagination?.querySelector(".ant-pagination-next:not(.ant-pagination-disabled) button:not([disabled])");
            if (request.action === "nextOpenPeriods") {
                if (!next) return {};
                next.click();
                return { openPeriodsAdvanced: true };
            }
            const resultRows = [...table.querySelectorAll("tbody tr.ant-table-row")].filter(visible);
            if (resultRows.length === 0 && !visible(table.querySelector("tbody tr.ant-table-placeholder"))) return {};
            if (!Number.isInteger(number) || number < 1 || resultRows.some(row => row.cells.length !== headers.length)) return {};

            const items = resultRows.map(row => {
                const cells = row.cells;
                const dateAndTime = clean(cells[date].innerText);
                const name = clean(cells[className].innerText);
                const subjectName = clean(cells[subject].innerText);
                const id = row.getAttribute("data-row-key");
                const key = id ? JSON.stringify([id, dateAndTime, name, subjectName]) : "";
                const check = openPeriodControl(cells[attendance], /^Prüfen$/i);
                const attendanceControl = check ?? openPeriodControl(cells[attendance],
                    /^(?:Abwesenheiten (?:ansehen|anzeigen)|Abwesenheitskontrolle anzeigen|Geprüft|Anzeigen|Details)$/i) ??
                    openPeriodControl(row, /^(?:Klassenbuch öffnen|Stunde im Klassenbuch öffnen)$/i);
                const contentControl = openPeriodControl(cells[content], /^Eingeben$/i);
                return {
                    row: { key, dateAndTime, className: name, subject: subjectName,
                        attendanceMissing: !!openPeriodControl(cells[attendance], /^Prüfen$/i, true),
                        contentMissing: !!openPeriodControl(cells[content], /^Eingeben$/i, true),
                        attendanceAction: !!attendanceControl },
                    attendanceControl, contentControl
                };
            });
            if (request.action === "openPeriodAction") {
                const matches = items.filter(item => item.row.key && item.row.key === request.periodKey);
                if (matches.length !== 1) return {};
                const control = request.periodAction === "Content" ? matches[0].contentControl : matches[0].attendanceControl;
                return openPeriodTarget(control);
            }
            const rows = items.map(item => item.row);
            const key = JSON.stringify(rows.map(row => row.key || row));
            return { openPeriods: { number, key, hasNext: !!next, rows } };
        }
        const notice = clean(document.querySelector('main,[role="main"]')?.innerText).slice(0, 800);
        return /keine berechtigung|zugriff verweigert|nicht berechtigt|keine zugriffsrechte/i.test(notice)
            ? { stage: "denied" } : {};
    }

    function openPeriodControl(scope, label, includeDisabled = false) {
        const controls = [...scope.querySelectorAll('button,a,[role="button"],input[type="button"],input[type="submit"]')]
            .filter(control => visible(control) && (includeDisabled || !control.disabled && control.getAttribute("aria-disabled") !== "true") &&
                [control.value, control.innerText, control.getAttribute("aria-label"), control.title].some(text => label.test(clean(text))));
        const matches = controls.filter(control => !controls.some(child => child !== control && control.contains(child)));
        return matches.length === 1 ? matches[0] : null;
    }

    function openPeriodTarget(control) {
        const target = control ? pointerTarget(control) : null;
        return { openPeriodX: target?.x, openPeriodY: target?.y };
    }

    function openPeriodTeachingForm() {
        if (location.pathname.replace(/\/$/, "") !== "/open-periods") return {};
        const fields = [...document.querySelectorAll("textarea")].filter(field => visible(field) &&
            [field.placeholder, field.getAttribute("aria-label"), ...[...(field.labels || [])].map(label => label.innerText)]
                .some(label => /^Lehrstoff(?: (?:hier )?(?:eingeben|eintragen))?$/i.test(clean(label))));
        if (fields.length !== 1) return {};
        const field = fields[0];
        let scope = field.parentElement;
        const close = /^(?:Abbrechen|Schließen)$/i;
        const save = /^Speichern$/i;
        while (scope && scope !== document.body && !(openPeriodControl(scope, close, true) && openPeriodControl(scope, save, true)))
            scope = scope.parentElement;
        if (!scope || scope === document.body) return {};

        if (request.action === "fillOpenPeriodContent") {
            if (field.disabled || field.readOnly || field.value !== request.periodOriginalContent ||
                typeof request.periodNewContent !== "string") return {};
            if (field.maxLength >= 0 && request.periodNewContent.length > field.maxLength)
                return { error: "Der Lehrstoff überschreitet die in WebUntis erlaubte Textlänge." };
            const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")?.set;
            if (!setter) return {};
            setter.call(field, request.periodNewContent);
            field.dispatchEvent(new Event("input", { bubbles: true }));
            return { openPeriodInputSet: true };
        }
        const button = openPeriodControl(scope, save);
        if (request.action === "submitOpenPeriodForm")
            return typeof request.periodNewContent === "string" && field.value === request.periodNewContent ? openPeriodTarget(button) : {};
        return { openPeriodForm: { content: field.value, absences: [], canSubmit: !!button, hasSubmitControl: true } };
    }

    function openPeriodAttendanceForm() {
        // The confirmation belongs to the class register opened by the selected row.
        const confirm = /^(?:Abwesenheiten (?:kontrolliert|bestätigen)|Abwesenheitskontrolle (?:bestätigen|abschließen)|Anwesenheit bestätigen)$/i;
        const scopeName = /^(?:Abwesenheiten|Abwesende(?: Schüler[*·: ]?innen)?|Abwesenheitskontrolle)(?:\s*\(?\d+\)?)?$/i;
        const noEntries = /^(?:Keine (?:eingetragenen )?(?:Abwesenheiten|Abwesenden|abwesenden Schüler[*·: ]?innen)|Alle (?:Schüler[*·: ]?innen )?anwesend)[.!]?$/i;
        const isName = caption => /^(?:Name|Schüler(?:[*/·: ]?innen?)?)$/i.test(caption);
        const isAbsenceTable = captions => captions.some(isName) &&
            (captions.some(col => /^(?:Abwesenheitsgrund|Abwesenheit)$/i.test(col)) ||
                (captions.some(col => /^(?:Beginn(?:zeit)?|Start(?:zeit)?|Von)$/i.test(col)) &&
                    captions.some(col => /^(?:Ende|Endzeit|Bis)$/i.test(col))));
        const documentsWithAttendance = [];
        for (const doc of documents) {
            const main = doc.querySelector('main,[role="main"]') ?? doc.body;
            if (!main) continue;
            const button = openPeriodControl(main, confirm);
            const hasSubmitControl = !!openPeriodControl(main, confirm, true);
            const headings = [...main.querySelectorAll('h1,h2,h3,h4,h5,legend,[role="heading"]')].filter(node =>
                visible(node) && scopeName.test(clean(node.innerText)) && !node.closest('nav,[role="navigation"]'));
            if (main.querySelector('.ant-spin-spinning,[aria-busy="true"]')) continue;
            const tables = [...main.querySelectorAll('table,[role="table"],[role="grid"]')].filter(visible)
                .flatMap(table => {
                    const rows = [...table.querySelectorAll('tr,[role="row"]')].filter(visible);
                    for (const [index, row] of rows.entries()) {
                        const columns = [...row.querySelectorAll('th,td,[role="columnheader"],[role="cell"],[role="gridcell"]')]
                            .map(col => clean(col.innerText));
                        if (isAbsenceTable(columns)) return [{ columns, rows: rows.slice(index + 1) }];
                    }
                    return [];
                });
            if (!hasSubmitControl && !headings.length && !tables.length) continue;
            const absences = tables.flatMap(({ rows, columns }) => rows.flatMap(row => {
                    const cells = [...row.querySelectorAll('td,[role="cell"],[role="gridcell"]')];
                    if (cells.length !== columns.length || row.matches(".ant-table-placeholder")) return [];
                    const values = cells.map((cell, index) => columns[index] &&
                        !/^(?:Aktionen?|Bearbeiten|Löschen)$/i.test(columns[index]) ? clean(cell.innerText) : "").filter(Boolean);
                    return values.length ? [values.join(" · ")] : [];
                }));
            const empty = [...main.querySelectorAll('p,span,[role="status"],.ant-empty-description')].some(node =>
                visible(node) && noEntries.test(clean(node.innerText)));
            const zero = headings.some(heading => /\b0\)?$/.test(clean(heading.innerText))) ||
                [...main.querySelectorAll('span,[aria-label]')].some(node => visible(node) &&
                    /^(?:Abwesende Schüler[*·: ]?innen|Abwesenheiten)\s*\(?0\)?$/i.test(clean(node.innerText || node.getAttribute("aria-label"))));
            if (tables.length || empty || zero) documentsWithAttendance.push({ absences, button, hasSubmitControl });
        }
        if (documentsWithAttendance.length !== 1) return {};
        const { absences, button, hasSubmitControl } = documentsWithAttendance[0];
        if (request.action === "submitOpenPeriodForm")
            return JSON.stringify(absences) === JSON.stringify(request.periodAbsences) ? openPeriodTarget(button) : {};
        return { openPeriodForm: { content: null, absences, canSubmit: !!button, hasSubmitControl } };
    }

    if (['lessonList', 'openLessonReport', 'lessonBack', 'prepareLessonExport', 'lessonExportFallback'].includes(request.action))
        return lessonCommand();
    const readingNotes = request.action === "absenceNotes";
    const absenceAction = ["absenceActions", "openExcuse", "excuseState"].includes(request.action);
    const absenceList = readingNotes || absenceAction;
    const readingTimes = request.action === "absenceTimes";
    if (absenceAction && location.pathname.replace(/\/$/, "") !== "/absences")
        return { stage: documents.some(loginForm) || loginRoute ? "login" : "loading" };
    if ((absenceList || readingTimes) && globalYear && globalYear !== String(request.targetSchoolYear))
        return { stage: "wrongYear" };
    if (request.action === "excuseState")
        return documents.some(loginForm) ? { stage: "login" } : absenceEditorState();
    const formId = absenceList ? "absenceListForm" : readingTimes ? "absenceTimesForm" : "classregReportForm";
    const classSelector = 'select[name="klasseOrStudentgroupId"],select[id="classregReportForm.idklasseId"]';
    const form = documents.map(doc => doc.getElementById(formId))
        .find(item => visible(item?.querySelector(classSelector)));
    if (!form) {
        if (documents.some(loginForm)) return { stage: "login" };
        const surface = documents.map(item => clean(item.body?.innerText).slice(0, 800)).join(" ");
        if (/keine berechtigung|zugriff verweigert|nicht berechtigt|keine zugriffsrechte/i.test(surface)) {
            return { stage: "denied" };
        }
        const atReports = location.pathname.replace(/\/$/, "") === "/class-register-reports" ||
            location.hash.includes("/class-register-reports");
        const classRegister = document.querySelector('a[href="/class-register-overview"],a[href="/class-register-reports"]') ??
            (request.mobile === true ? [...document.querySelectorAll('a[href*="class-register"]')].find(link =>
                link.origin === location.origin && (/^\/class-register-(?:overview|reports)\/?$/.test(link.pathname) ||
                    /^#\/(?:[^?#/]+\/)*class-register-(?:overview|reports)(?:[/?]|$)/.test(link.hash))) : null);
        const landing = request.allowLandingAsSignedIn !== false && location.pathname === "/" && document.readyState === "complete";
        if (visible(classRegister) || request.mobile === true && (classRegister || globalYear) || landing) {
            return { stage: "signedIn", atReports, hasFrame: frames.length > 0 };
        }
        if (loginRoute) return { stage: "login" };
        return { stage: "loading", atReports, hasFrame: frames.length > 0 };
    }

    const doc = form.ownerDocument;
    const page = doc.defaultView;
    const classSelect = form.querySelector(classSelector);
    const studentSelect = form.querySelector('select[name="studentId"],select[id="classregReportForm.idstudentId"]');
    const all = [...(studentSelect?.options ?? [])].find(option => option.value === "-1" || /^[- ]*alle\b/i.test(clean(option.text)));
    const options = select => [...(select?.options ?? [])].filter(option =>
        option.value && option.value !== "-1" && !option.disabled && !/^[- ]*alle\b/i.test(clean(option.text)))
        .map(option => ({ id: option.value, name: clean(option.text) }));
    const reportName = request.kind === "Timetable" ? "Tagesübersicht Klasse" : "Fehlzeiten pro Klasse";
    const dateInputs = ["startDate", "endDate"].map(name => form.querySelector(`[id="${formId}.id${name}"]`));
    // WebUntis replaces the form via AJAX, leaving the iframe's timeOrigin unchanged.
    const formStamp = classSelect.dataset.untisAuswertungForm ??= page.crypto.randomUUID();
    const trackRoster = request.action === "probe" || request.action === "configureRange";
    const rosterStamp = trackRoster && studentSelect && (studentSelect.dataset.untisAuswertungRoster ??= page.crypto.randomUUID());
    const state = {
        stage: "reports",
        globalYear,
        classId: classSelect.value,
        hasStudentFilter: !!all,
        allStudents: !!all && studentSelect.value === all.value,
        hasDateInputs: dateInputs.every(visible) && (absenceList || readingTimes || request.action === "configureRange" ||
            !!form.querySelector('button[aria-label="CSV-Ausgabe"]')),
        formStamp,
        rosterStamp: rosterStamp ? rosterStamp + ":" + [...studentSelect.options].map(option => option.value).join("|") : null,
        classes: request.includeClasses ? options(classSelect) : [],
        students: request.roster ? options(studentSelect) : []
    };

    const changeSelect = (control, value) => {
        if (control.value === value) return;
        control.value = value;
        control.dispatchEvent(new page.Event("input", { bubbles: true }));
        control.dispatchEvent(new page.Event("change", { bubbles: true }));
    };
    if (absenceAction) return absenceActions();
    if (request.action === "selectClass") {
        const choice = options(classSelect).find(option => option.id === request.classId);
        if (!choice) return { error: "Die ausgewählte Klasse ist im Berichtsformular nicht verfügbar." };
        if (classSelect.value !== choice.id) changeSelect(classSelect, choice.id);
        return state;
    }
    if (request.action === "selectAll") {
        if (classSelect.value !== request.classId || !all)
            return { error: "Die Auswahl «Alle Schüler*innen» ist für diese Klasse nicht verfügbar." };
        changeSelect(studentSelect, all.value);
        return state;
    }
    if (request.action === "probe") return state;

    function widgetById(id, ownerWindow = page) {
        const legacy = ownerWindow.dijit?.byId?.(id);
        if (legacy) return legacy;
        try { return ownerWindow.require?.("dijit/registry")?.byId(id); }
        catch { return null; }
    }
    function dateWidget(field) {
        const id = field.closest("[widgetid]")?.getAttribute("widgetid") ?? field.id;
        return widgetById(id);
    }
    function asIso(value) {
        if (value && typeof value.getFullYear === "function" && Number.isFinite(value.getTime())) {
            return [value.getFullYear(), String(value.getMonth() + 1).padStart(2, "0"),
                String(value.getDate()).padStart(2, "0")].join("-");
        }
        const text = clean(value);
        const german = /^(\d{1,2})\.(\d{1,2})\.(\d{4})$/.exec(text);
        if (german) return [german[3], german[2].padStart(2, "0"), german[1].padStart(2, "0")].join("-");
        if (/^\d{8}$/.test(text)) return text.slice(0, 4) + "-" + text.slice(4, 6) + "-" + text.slice(6);
        return /^\d{4}-\d{2}-\d{2}$/.test(text) ? text : "";
    }
    function pointerTarget(element, block = "center") {
        if (!visible(element)) return null;
        const doc = element.ownerDocument;
        const frame = doc === document ? null : frames.find(item => item.contentDocument === doc);
        if (doc !== document && !frame) return null;
        frame?.scrollIntoView({ block: "nearest", inline: "nearest", behavior: "instant" });
        element.scrollIntoView({ block, inline: "nearest", behavior: "instant" });
        const rect = element.getBoundingClientRect();
        const localX = rect.left + rect.width / 2;
        const localY = rect.top + rect.height / 2;
        const hit = doc.elementFromPoint(localX, localY);
        const box = frame?.getBoundingClientRect();
        const scaleX = frame && frame.offsetWidth ? box.width / frame.offsetWidth : 1;
        const scaleY = frame && frame.offsetHeight ? box.height / frame.offsetHeight : 1;
        const x = box ? box.left + (frame.clientLeft + localX) * scaleX : localX;
        const y = box ? box.top + (frame.clientTop + localY) * scaleY : localY;
        return rect.width > 0 && rect.height > 0 && hit && element.contains(hit) &&
            (!frame || document.elementFromPoint(x, y) === frame) ? { x, y } : null;
    }

    function browserLoginAction() {
        const controls = 'a,button,[role="button"],[role="link"]';
        const label = /^(?:im browser (?:öffnen|fortfahren)|(?:open|continue) in (?:the )?browser)$/i;
        const matchesLabel = node => [node.getAttribute("aria-label"), node.innerText || node.textContent]
            .some(text => label.test(clean(text).normalize("NFC")));
        const matches = documents.flatMap(doc => {
            const links = [...doc.querySelectorAll(controls)].filter(available);
            if (links.length || !/willkommen bei web\s*untis|den stundenplan immer dabei/i.test(clean(doc.body?.innerText)))
                return links;
            return [...doc.querySelectorAll("div,p,span")].filter(available);
        });
        const actions = matches.filter(node => !matches.some(child => child !== node && node.contains(child)));
        return actions.length === 1 ? actions[0] : null;

        function available(node) {
            return visible(node) && !node.closest('[hidden],[inert],[aria-hidden="true"],[aria-disabled="true"],:disabled') &&
                node.ownerDocument.defaultView.getComputedStyle(node).visibility === "visible" && matchesLabel(node);
        }
    }

    function selectYearPreset(form, dates, selectValue) {
        const isSchoolYear = label => /^(aktuelles schuljahr|current school year)$/i.test(clean(label));
        for (const control of form.querySelectorAll("select")) {
            const choice = [...control.options].find(option => !option.disabled && isSchoolYear(option.text));
            if (!choice || control.disabled) continue;
            const schoolYearSelected = control.value === choice.value;
            selectValue(control, choice.value);
            return { ...dates, schoolYearRequested: true, schoolYearSelected };
        }
        const marker = form.querySelector('input[name="selectedDateRange"]');
        const range = marker?.parentElement?.querySelector('[widgetid^="dijit_form_FilteringSelect_"]');
        if (!range) return { ...dates, schoolYearUnavailable: true };
        const menu = form.ownerDocument.getElementById(range.getAttribute("widgetid") + "_popup");
        const option = [...(menu?.querySelectorAll('[role="option"]') ?? [])]
            .find(item => visible(item) && isSchoolYear(item.textContent));
        const target = pointerTarget(option ?? range.querySelector(".dijitDownArrowButton"), "nearest");
        return { ...dates, schoolYearOption: !!option, schoolYearX: target?.x, schoolYearY: target?.y };
    }
    function lessonCommand() {
        if (documents.some(loginForm)) return { stage: 'login' };
        if (location.pathname !== '/my-lessons' || (globalYear && globalYear !== String(request.targetSchoolYear))) return {};
        const rosterLabel = 'Schüler*innen im Unterricht';
        const report = documents.map(doc => doc.getElementById('repCommand')).find(form => visible(form));
        if (report) {
            const formStamp = report.dataset.untisAuswertungForm ??= report.ownerDocument.defaultView.crypto.randomUUID();
            const state = { stage: 'lessonReport', formStamp };
            if (request.action === 'lessonBack') {
                const back = [...report.ownerDocument.querySelectorAll('button,[role="button"]')].find(node =>
                    visible(node) && clean(report.ownerDocument.getElementById(node.getAttribute('aria-labelledby'))?.textContent ||
                        node.textContent).endsWith('Zurück'));
                if (!back) return state;
                return lessonButton(back, state, 'Zurück');
            }
            if (request.action === 'lessonList' || request.action === 'openLessonReport') return state;
            const row = [...report.querySelectorAll('tr')].find(tr => clean(tr.cells[0]?.textContent) === rosterLabel);
            const button = row?.querySelector('button[aria-label="CSV-Ausgabe"]');
            if (!button || button.disabled) return { ...state, error: 'Der Bericht «Schüler*innen im Unterricht» bietet keine CSV-Ausgabe.' };
            const metadata = [...report.ownerDocument.querySelectorAll('tr')].filter(row => !row.contains(report) && row.cells.length === 2);
            const value = label => clean(metadata.find(row => clean(row.cells[0].textContent) === label)?.cells[1]?.textContent);
            const subject = value('Fach');
            const group = value('Schülergruppe');
            const classes = value('Klasse') || value('Klassen');
            if (!subject || subject !== request.lesson?.subject || (group && request.lesson.group && group !== request.lesson.group) ||
                (classes && request.lesson.classes.length > 0 && !classNames(classes).some(name => request.lesson.classes.includes(name))))
                return { ...state, error: 'Der geöffnete WebUntis-Bericht gehört nicht zur gewählten Unterrichtszeile.' };
            return exportButton(button, state);
        }
        const form = documents.map(doc => doc.getElementById('lessonListForm')).find(form => visible(form));
        if (!form) {
            const denied = documents.some(doc => /keine berechtigung|zugriff verweigert|nicht berechtigt|keine zugriffsrechte/i
                .test(clean(doc.body?.innerText).slice(0, 800)));
            return denied ? { error: 'WebUntis meldet fehlende Berechtigung für «Mein Unterricht».' } : {};
        }
        const formStamp = form.dataset.untisAuswertungForm ??= form.ownerDocument.defaultView.crypto.randomUUID();
        const state = { stage: 'lessonList', formStamp };
        const from = form.querySelector('[id="lessonListForm.idstartDate"]');
        const to = form.querySelector('[id="lessonListForm.idendDate"]');
        if (asIso(from?.value) !== request.from || asIso(to?.value) !== request.to ||
            [from, to].some(field => field?.getAttribute('aria-invalid') === 'true')) {
            if (request.action === 'openLessonReport') return state;
            return selectYearPreset(form, state, (control, value) => {
                if (control.value === value) return;
                control.value = value;
                control.dispatchEvent(new form.ownerDocument.defaultView.Event('change', { bubbles: true }));
            });
        }
        const table = form.ownerDocument.getElementById('lessonListForm.lessons');
        if (!table) return /nichts anzuzeigen|keine (daten|einträge|unterrichte)/i.test(clean(form.innerText))
            ? { ...state, rangeReady: true, lessons: [] } : state;
        const header = [...table.rows].find(row => [...row.cells].some(cell => cell.tagName === 'TH'));
        const columns = [...(header?.cells ?? [])].map(cell => clean(cell.textContent));
        const subjectIndex = columns.indexOf('Fach');
        const reportIndex = columns.indexOf('Berichte');
        if (subjectIndex < 0 || reportIndex < 0) return { ...state, error: 'Die Unterrichtsliste enthält keine Fach- oder Berichtsspalte.' };
        const occurrences = new Map();
        const lessons = [];
        for (const row of table.rows) {
            if (row.cells[subjectIndex]?.tagName !== 'TD') continue;
            const text = index => clean(row.cells[index]?.textContent);
            const subject = text(subjectIndex);
            if (!subject || /^[-–—]$/.test(subject)) continue;
            const classCell = row.cells[columns.indexOf('Klasse')];
            const classLabels = [...(classCell?.querySelectorAll('[data-dojo-type$="/Tooltip"]') ?? [])]
                .map(node => clean(node.textContent)).filter(Boolean);
            const classes = [...new Set(classLabels.length > 1 ? classLabels : classNames(classCell?.textContent ?? ''))];
            const group = text(columns.indexOf('Schülergruppe'));
            const rowKey = JSON.stringify([classes, group, subject, text(columns.indexOf('Lehrkraft')),
                text(columns.indexOf('Von')), text(columns.indexOf('Bis'))]);
            const ordinal = (occurrences.get(rowKey) ?? 0) + 1;
            occurrences.set(rowKey, ordinal);
            const key = rowKey + ':' + ordinal;
            lessons.push({ key, classes, group, subject });
            if (request.action !== 'openLessonReport' || request.lesson?.key !== key) continue;
            const button = row.cells[reportIndex]?.querySelector('button[aria-label="Berichte"]');
            if (!button || button.disabled) return { ...state, error: 'Für diese Unterrichtszeile sind keine Berichte verfügbar.' };
            return lessonButton(button, state, 'Berichte');
        }
        if (request.action === 'openLessonReport') return { ...state, error: 'Die Unterrichtszeile wurde in WebUntis nicht wiedergefunden.' };
        return { ...state, rangeReady: true, lessons };
    }
    function lessonButton(button, state, label) {
        if (request.mobileLesson) {
            const target = pointerTarget(button, "nearest");
            return { ...state, changedField: label, lessonActionX: target?.x, lessonActionY: target?.y };
        }
        button.focus({ preventScroll: true });
        return { ...state, changedField: label };
    }
    function classNames(text) {
        return String(text).split(/[,;|\n]+/).map(clean).filter(Boolean);
    }
    function exportButton(button, state) {
        if (request.action === 'exportFallback' || request.action === 'lessonExportFallback') {
            if (activeExport?.id !== request.exportId || activeExport.formStamp !== state.formStamp)
                return { error: 'Das Berichtsformular hat sich vor dem CSV-Klick geändert.' };
            if (!activeExport.clicked) button.click();
            return { ...state, exportClicked: activeExport.clicked };
        }
        const target = request.action === 'prepareLessonExport' && !request.mobileLesson ? null : pointerTarget(button);
        const notices = reportNotices();
        const prepared = { id: request.exportId, formStamp: state.formStamp,
            previousLinks: csvLinks(notices), previousEmptyNotices: new Set(emptyNotices(notices)), clicked: false };
        exportHost.untisAuswertungExport = prepared;
        button.addEventListener('click', () => { prepared.clicked = true; }, { capture: true, once: true });
        if (request.action === 'prepareLessonExport') {
            prepared.expectedReportName = 'LessonStudentList';
            button.focus({ preventScroll: true });
        }
        return { ...state, exportX: target?.x ?? null, exportY: target?.y ?? null };
    }
    if (request.action === "schoolYear" || request.action === "schoolYearDates") {
        if (!state.hasDateInputs) return state;
        const dates = { ...state, schoolYearFrom: asIso(dateInputs[0].value), schoolYearTo: asIso(dateInputs[1].value) };
        if (request.action === "schoolYearDates") return dates;
        return selectYearPreset(form, dates, changeSelect);
    }
    if (readingNotes || readingTimes) {
        if (request.waitForFormStamp === formStamp) return state;
        const className = clean(request.className).toLowerCase();
        const nameMatches = readingTimes && clean(classSelect.selectedOptions?.[0]?.text).toLowerCase() === className;
        if (readingTimes ? !nameMatches : classSelect.value !== request.classId) {
            const choice = request.className && readingTimes
                ? options(classSelect).filter(item => item.name.toLowerCase() === className)
                : options(classSelect).filter(item => item.id === request.classId);
            if (choice.length !== 1) return { ...state, notesUnavailable: true };
            if (choice[0].id !== classSelect.value) {
                changeSelect(classSelect, choice[0].id);
                return { ...state, changedField: "Klasse" };
            }
        }
        const filterNames = readingTimes ? ['subjectId', 'absenceReasonId', 'periodExcuseStatusId'] : ['absenceReasonId', 'excuseStatusId', 'guardianNotified'];
        for (const select of [studentSelect, ...filterNames
            .map(name => form.querySelector(`select[name="${name}"]`))]) {
            if (!select) continue;
            const unfiltered = [...select.options].find(item => !item.disabled && /^[- ]*alle\b/i.test(clean(item.text)));
            if (unfiltered && select.value !== unfiltered.value) {
                changeSelect(select, unfiltered.value);
                return { ...state, changedField: select.name };
            }
        }
    }
    const configuringRange = request.action === "configureRange";
    const classMatches = readingTimes ? clean(classSelect.selectedOptions?.[0]?.text).toLowerCase() === clean(request.className).toLowerCase()
        : classSelect.value === request.classId;
    if (!configuringRange && (!classMatches || !state.allStudents)) {
        return { error: "Die ausgewählte Klasse oder der Schülerfilter wurde noch nicht übernommen." };
    }
    if (dateInputs.some(field => !field)) return { error: "Die Datumsfelder der Berichtsseite fehlen." };

    function setDate(field, iso) {
        const widget = dateWidget(field);
        const [year, month, day] = iso.split("-").map(Number);
        if (widget?.set) {
            widget.set("value", new page.Date(year, month - 1, day), true);
            return;
        }
        field.value = field.type === "date" ? iso : iso.split("-").reverse().join(".");
        field.dispatchEvent(new page.Event("input", { bubbles: true }));
        field.dispatchEvent(new page.Event("change", { bubbles: true }));
        field.dispatchEvent(new page.FocusEvent("blur"));
    }
    function matchesDate(field, i) {
        const widget = dateWidget(field);
        const widgetDate = asIso(widget?.get?.("value"));
        const wanted = i === 0 ? request.from : request.to;
        return asIso(field.value) === wanted &&
            (!widget || widgetDate === wanted) &&
            field.getAttribute("aria-invalid") !== "true" &&
            field.closest('[role="combobox"]')?.getAttribute("aria-invalid") !== "true";
    }
    function changeDate() {
        const order = request.from > asIso(dateInputs[1].value) ? [1, 0] : [0, 1];
        const index = order.find(i => !matchesDate(dateInputs[i], i));
        setDate(dateInputs[index], index === 0 ? request.from : request.to);
        return index === 0 ? "Startdatum" : "Enddatum";
    }

    function fitMobileLogin(field) {
        const previous = exportHost.fehlzeitenMxLoginLayout;
        if (previous?.field === field) return;
        previous?.restore();
        delete exportHost.fehlzeitenMxLoginLayout;
        if (!field) return;

        const owner = field.ownerDocument;
        const frame = owner.defaultView.frameElement;
        const bodyAttr = "data-fehlzeiten-mx-login-content";
        const outerAttr = "data-fehlzeiten-mx-login-frame-parent";
        const frameAttr = "data-fehlzeiten-mx-login-frame";
        const markers = [];
        const sheets = [];
        let viewport;
        if (!document.querySelector('meta[name="viewport"]') && document.head) {
            viewport = document.createElement("meta");
            viewport.name = "viewport";
            viewport.content = "width=device-width, initial-scale=1";
            document.head.append(viewport);
        }
        markParents(field.form ?? field, bodyAttr);
        addRules(owner, `
            [${bodyAttr}] { overflow: visible !important; height: auto !important; max-height: none !important; }
            html[${bodyAttr}] { overflow-y: auto !important; min-height: 100% !important; }
        `);
        if (frame) {
            markParents(frame.parentElement, outerAttr);
            mark(frame, frameAttr);
            addRules(document, `
                [${outerAttr}] { overflow: visible !important; transform: none !important; contain: none !important; }
                [${frameAttr}] {
                    position: fixed !important; inset: 0 !important; width: 100% !important; height: 100% !important;
                    max-height: none !important; max-width: none !important; margin: 0 !important;
                    padding: 0 !important; border: 0 !important; z-index: 2147483647 !important;
                }
            `);
        }
        exportHost.fehlzeitenMxLoginLayout = { field, restore() {
            for (const [node, attr] of markers) node.removeAttribute(attr);
            for (const [doc, sheet] of sheets)
                doc.adoptedStyleSheets = doc.adoptedStyleSheets.filter(active => active !== sheet);
            viewport?.remove();
        } };

        function markParents(node, attr) {
            for (let element = node; element; element = element.parentElement) mark(element, attr);
        }

        function mark(node, attr) {
            node.setAttribute(attr, "");
            markers.push([node, attr]);
        }

        function addRules(doc, css) {
            const sheet = new doc.defaultView.CSSStyleSheet();
            sheet.replaceSync(css);
            doc.adoptedStyleSheets = [...doc.adoptedStyleSheets, sheet];
            sheets.push([doc, sheet]);
        }
    }

    function absenceActions() {
        if (request.waitForFormStamp === formStamp) return state;
        if (!globalYear) return state;
        const opening = request.action === "openExcuse";
        const entireClass = request.classAbsences === true;
        const day = request.absenceDay;
        const isoDay = /^\d{4}-\d{2}-\d{2}$/;
        if (!isoDay.test(request.from) || !isoDay.test(request.to) || request.from > request.to ||
            ((!entireClass || opening) && (!isoDay.test(day) || day < request.from || day > request.to)) ||
            (!entireClass && (day !== request.from || day !== request.to)))
            return unavailable("Der gewünschte WebUntis-Tag konnte nicht bestätigt werden.");
        const key = absenceLabel;
        const wantedClass = options(classSelect).filter(option =>
            option.id === request.classId && key(option.name) === key(request.className));
        if (wantedClass.length !== 1) return unavailable("Die Klasse ist in WebUntis nicht eindeutig verfügbar.");
        if (classSelect.value !== wantedClass[0].id) {
            changeSelect(classSelect, wantedClass[0].id);
            return changed("Klasse");
        }
        const students = options(studentSelect).filter(option => /^\d+$/.test(option.id));
        const person = request.absencePerson;
        let student;
        if (!entireClass || opening) {
            const matches = students.filter(option => key(option.name) === key(person?.name) && (!person?.id || option.id === person.id));
            if (matches.length !== 1) return unavailable("Die Person konnte in der WebUntis-Klassenliste nicht eindeutig bestätigt werden.");
            [student] = matches;
        }
        const studentFilter = entireClass ? [...(studentSelect?.options ?? [])].find(option => !option.disabled &&
            (option === all || /^(alle\b|[-–—]+$)/i.test(clean(option.text)))) : student;
        if (!studentFilter) return unavailable("WebUntis bietet keine Abwesenheitsliste für die ganze Klasse an.");
        const studentFilterValue = entireClass ? studentFilter.value : studentFilter.id;
        if (studentSelect.value !== studentFilterValue) {
            if (studentSelect.disabled) return unavailable("Der Schülerfilter lässt sich in WebUntis nicht ändern.");
            changeSelect(studentSelect, studentFilterValue);
            return changed("Schülerfilter");
        }
        for (const name of ["absenceReasonId", "excuseStatusId", "guardianNotified"]) {
            const filter = form.querySelector(`select[name="${name}"]`);
            const unfiltered = [...(filter?.options ?? [])].find(option => !option.disabled && /^[- ]*alle\b/i.test(clean(option.text)));
            if (filter && unfiltered && filter.value !== unfiltered.value) {
                changeSelect(filter, unfiltered.value);
                return changed(name);
            }
        }
        const minors = form.querySelector('input[type="checkbox"][name="withMinorStudentsOnly"]:checked');
        if (minors) {
            if (minors.disabled) return unavailable("WebUntis bietet nur eine gefilterte Abwesenheitsliste an.");
            minors.click();
            return changed("Altersfilter");
        }
        const search = form.querySelector('input[name="searchString"]');
        if (search?.value.trim()) {
            const submit = form.querySelector("button.icon-search");
            if (!enabled(submit)) return unavailable("Der Suchfilter konnte in WebUntis nicht zurückgesetzt werden.");
            search.value = "";
            submit.click();
            return changed("Suche");
        }
        if (!state.hasDateInputs || dateInputs.some(field => !field)) return state;
        if (!dateInputs.every(matchesDate)) return changed(changeDate());
        const table = doc.getElementById("absenceListForm.absences");
        if (!table && entireClass && !opening &&
            !/keine\s+(daten|einträge|ergebnisse|abwesenheiten)|0\s+elemente?\s+gefunden/i.test(clean(form.innerText))) return state;
        if (!table)
            return opening ? unavailable("Der Eintrag fehlt in der aktuellen WebUntis-Abwesenheitsliste.") :
                { ...state, absenceActionsReady: true, editableAbsences: [] };
        const headings = [...(table.tHead?.rows[0]?.cells ?? [])].map(cell => key(cell.textContent));
        const fields = ["schüler*innen", "klasse", "von", "beginn", "bis", "ende", "status"].map(label => headings.indexOf(label));
        if (fields.some(index => index < 0)) return unavailable("Die Spalten der WebUntis-Abwesenheitsliste konnten nicht bestätigt werden.");
        if (form.querySelector('.pagination,.pager,[class*="paging" i]'))
            return unavailable("WebUntis liefert nur einen Ausschnitt der Abwesenheitsliste.");
        const reasonField = headings.indexOf("grund");
        const [personField, classField, fromField, startField, toField, endField, statusField] = fields;
        const idsByName = new Map();
        for (const candidate of students) {
            const name = key(candidate.name);
            idsByName.set(name, idsByName.has(name) ? "" : candidate.id);
        }
        const matchesById = new Map();
        for (const row of [...table.tBodies].flatMap(body => [...body.rows])) {
            if (row.cells.length !== headings.length) continue;
            const id = row.querySelector('input[type="checkbox"][name="selId"]')?.value;
            if (!id || !/^\d+$/.test(id)) continue;
            const text = index => clean(row.cells[index]?.textContent);
            const studentName = text(personField);
            const studentId = entireClass ? idsByName.get(key(studentName)) ?? "" : student.id;
            if ((!entireClass && key(studentName) !== key(student.name)) || key(text(classField)) !== key(request.className))
                return unavailable("WebUntis zeigt Zeilen außerhalb des bestätigten Filters an.");
            const fromDay = asIso(text(fromField));
            const toDay = asIso(text(toField));
            if (!fromDay || !toDay || fromDay > toDay || fromDay > request.to || toDay < request.from) continue;
            if (matchesById.has(id)) return unavailable("WebUntis zeigt dieselbe Abwesenheitskennung mehrfach an.");
            const statusCell = row.cells[statusField];
            const excuse = statusCell.querySelector("button.icon-questionmark") ??
                [...statusCell.querySelectorAll("a[href]")].find(link =>
                    /^javascript:absenceListForm\.excuseAbsence\(\s*(\d+)\s*,\s*\d+\s*\);\s*void\(0\);?$/i
                        .exec(link.getAttribute("href") ?? "")?.[1] === id);
            const labels = [statusCell.textContent, statusCell.title, statusCell.getAttribute("aria-label"),
                ...[...statusCell.querySelectorAll('[title],[aria-label]')]
                    .flatMap(node => [node.title, node.getAttribute("aria-label")])]
                .map(text => clean(text).replace(/\s*\/\s*\d+$/, ""));
            const status = labels.find(excuseStatus) ??
                clean(excuse?.title || excuse?.textContent || statusCell.textContent).replace(/\s*\/\s*\d+$/, "");
            matchesById.set(id, {
                value: { id, studentName, studentId,
                    from: fromDay, to: toDay, start: absenceTime(text(startField)), end: absenceTime(text(endField)),
                    status, reason: text(reasonField), canExcuse: enabled(excuse) && !!studentId },
                excuse
            });
        }
        if (!opening) {
            const notes = readAbsenceNotes(table);
            return { ...state, absenceActionsReady: true, editableAbsences: [...matchesById.values()].map(row => row.value),
                notesReady: notes != null, absenceNotes: notes ?? [] };
        }
        const row = matchesById.get(request.absenceRow?.id);
        const picked = request.absenceRow;
        const control = row?.excuse;
        if (!row || !enabled(control) || row.value.studentId !== student.id || day < row.value.from || day > row.value.to ||
            row.value.from !== picked.from || row.value.to !== picked.to ||
            row.value.start !== picked.start || row.value.end !== picked.end)
            return unavailable("Dieser Eintrag hat sich geändert oder ist gesperrt. Wähle die Tageszelle erneut.");
        if (editor || [...doc.querySelectorAll('[role="dialog"]')].some(visible))
            return unavailable("In der WebUntis-Ansicht ist bereits ein Dialog geöffnet.");
        exportHost.fehlzeitenMxAbsenceEditor = { id: request.editorId, doc, person: student.name, saveRequested: false };
        // Return before WebUntis opens the editor or runs any of its native prompts.
        page.setTimeout(() => control.click(), 0);
        return { ...state, absenceEditorRequested: true };

        function changed(changedField) { return { ...state, changedField }; }
        function unavailable(error) { return { ...state, error }; }
    }

    function enabled(control) {
        return visible(control) && !control.disabled && control.getAttribute("aria-disabled") !== "true" &&
            !control.classList.contains("dijitDisabled");
    }

    function absenceLabel(value) { return clean(value).normalize("NFC").toLowerCase(); }

    function excuseStatus(label) {
        const value = absenceLabel(label).replace(/^\[\s*(.*?)\s*\]$/, "$1");
        if (/^(entschuldigt|akzeptiert|excused)$/.test(value)) return "entschuldigt";
        if (/^(offen|ausstehend|pending)$/.test(value)) return "offen";
        if (/^(nicht entschuldigt|unentschuldigt|nicht akzeptiert|unexcused)$/.test(value)) return "unentschuldigt";
        return null;
    }

    function absenceTime(value) {
        const time = clean(value);
        return /^\d:\d{2}$/.test(time) ? "0" + time : time;
    }

    function readAbsenceNotes(table) {
        const rows = [...(table?.rows ?? [])];
        const header = rows.find(row => [...row.cells].some(cell => cell.tagName === "TH"));
        if (!header) return null;
        const headings = [...header.cells].map(cell => clean(cell.textContent).toLowerCase());
        const name = headings.indexOf("schüler*innen");
        const from = headings.indexOf("von");
        const to = headings.indexOf("bis");
        const reason = headings.indexOf("grund");
        const text = headings.indexOf("text");
        const excuseText = headings.indexOf("entschuldigungstext");
        if (name < 0 || from < 0 || to < 0 || (reason < 0 && text < 0 && excuseText < 0)) return null;
        return rows.filter(row => row.cells.length === headings.length && row.cells[name].tagName === "TD")
            .map(row => {
                const cell = index => row.cells[index]?.textContent?.trim() ?? "";
                return { name: clean(cell(name)), from: asIso(cell(from)), to: asIso(cell(to)),
                    reason: cell(reason), text: cell(text), excuseText: cell(excuseText) };
            }).filter(note => note.name && note.from && note.to && (note.reason || note.text || note.excuseText));
    }

    function absenceEditorState() {
        if (editor?.id !== request.editorId) return {};
        const { doc } = editor;
        if (editor.dialog) {
            const closed = editor.closed === true || !visible(editor.dialog);
            return { absenceEditorVisible: !closed, absenceEditorClosed: closed,
                absenceEditorSaveRequested: editor.saveRequested, absenceEditorRequestedStatus: editor.requestedStatus,
                editorWidth: editor.width, editorHeight: editor.height };
        }
        if (!documents.includes(doc)) return {};
        const form = doc.getElementById("excuseForm");
        const current = form?.closest('[role="dialog"]');
        if (!visible(current)) return {};
        const title = absenceLabel(current.querySelector(".dijitDialogTitle")?.textContent);
        if (title !== absenceLabel("Entschuldigung für " + editor.person))
            return { error: "WebUntis hat die Person im Entschuldigungsdialog nicht bestätigt." };

        const pane = form.closest(".dijitDialogPaneContent");
        if (!pane || !current.contains(pane)) return { error: "Das WebUntis-Entschuldigungsformular konnte nicht erkannt werden." };
        const page = doc.defaultView;
        const frame = page.frameElement;
        const mobile = request.mobileEditor === true;
        if (mobile) {
            const head = document.head;
            const viewport = head?.querySelector('meta[name="viewport"]') ?? document.createElement("meta");
            viewport.name = "viewport";
            viewport.content = "width=device-width, initial-scale=1, maximum-scale=4, user-scalable=yes";
            if (!viewport.isConnected) head?.append(viewport);
        }

        // The host sizes the window. Keep Dijit from fitting this dialog inside it a second time.
        const widget = widgetById(current.getAttribute("widgetid") || current.id, page);
        if (widget?.domNode === current) {
            if (Number.isFinite(widget.maxRatio)) widget.maxRatio = Infinity;
            if (mobile && typeof widget.autofocus === "boolean") widget.autofocus = false;
        }

        // The scroll area can be an inner wrapper. Let every ancestor of the original form grow with it.
        const parts = [current.querySelector(".dijitDialogTitleBar"), current.querySelector(".dijitDialogPaneActionBar")].filter(Boolean);
        for (let part = form; part !== current; part = part.parentElement) parts.push(part);
        const naturalSize = { width: "auto", height: "auto", "min-width": "0px", "min-height": "0px",
            "max-width": "none", "max-height": "none", overflow: "visible" };
        const dialogStyle = { ...naturalSize, position: "absolute", inset: "0px auto auto 0px",
            width: "max-content", margin: "0px", "box-sizing": "border-box", "box-shadow": "none" };
        if (mobile) Object.assign(dialogStyle, { position: "fixed", inset: "0px",
            width: "100%", height: "100%", overflow: "auto" });
        const partStyle = { ...naturalSize, position: "relative", inset: "auto" };
        const content = mobile ? [...current.children] : [];
        const fieldSelector = 'input:not([type="hidden"]):not([type="button"]):not([type="submit"]):not([type="reset"]),' +
            'select,textarea,[role="combobox"],.dijitTextBox,.dijitSelect';
        let formScale = 1;
        let selectField;
        if (mobile) {
            fitMobileViewport(current);
            if (frame) fitMobileViewport(frame);
            styleSelectMenus();
        }
        applyLayout();

        addLayout(doc, `
            html { background: white !important; overflow: auto !important; }
            body { margin: 0 !important; min-width: 0 !important; min-height: 0 !important; }
            [data-fehlzeiten-mx-excuse-background] { display: none !important; }
        `);
        const background = doc.getElementById("app") ?? doc.getElementById("absencelist");
        for (const layer of [background, ...doc.querySelectorAll(".dijitDialogUnderlayWrapper")]) {
            if (!layer || layer.contains(current)) continue;
            layer.inert = true;
            layer.setAttribute("data-fehlzeiten-mx-excuse-background", "");
        }

        if (frame && !mobile) {
            frame.setAttribute("data-fehlzeiten-mx-excuse-frame", "");
            addLayout(frame.ownerDocument, `
                html, body { overflow: hidden !important; }
                [data-fehlzeiten-mx-excuse-frame] {
                    position: fixed !important; inset: 0 !important;
                    width: 100vw !important; height: 100vh !important;
                    min-width: 0 !important; min-height: 0 !important;
                    max-width: none !important; max-height: none !important;
                    margin: 0 !important; padding: 0 !important; border: 0 !important;
                    box-sizing: border-box !important; z-index: 2147483647 !important;
                }
            `);
        }
        page.scrollTo(0, 0);
        if (mobile) {
            // Dijit focuses the first editable field on open. Defer text focus until the teacher taps the form.
            if (form.contains(doc.activeElement)) doc.activeElement.blur();
            fitFormWidth();
        }
        const size = measure();
        if (!size) return { error: "Die Größe des WebUntis-Entschuldigungsformulars konnte nicht bestimmt werden." };
        if (!mobile) {
            // Fix the measured width before the desktop window changes, so wrapping stays stable.
            dialogStyle.width = (size.width - 2) + "px";
            applyLayout();
        }
        Object.assign(editor, size, { dialog: current });

        doc.addEventListener("click", onButton, true);
        if (mobile) {
            doc.addEventListener("keydown", onEditorKey, true);
            form.addEventListener("pointerdown", onSelectField, true);
            form.addEventListener("focusin", onSelectField, true);
        }
        form.addEventListener("submit", onSave);
        const observer = new page.MutationObserver(() => {
            if (visible(current)) applyLayout();
            else notify("closed");
        });
        observer.observe(current, { attributes: true, attributeFilter: ["style", "hidden", "aria-hidden"] });
        for (const part of parts) observer.observe(part, { attributes: true, attributeFilter: ["style"] });
        observer.observe(current.parentElement, { childList: true });
        const resizeObserver = new page.ResizeObserver(() => {
            if (mobile) fitFormWidth();
            const size = measure();
            if (!size || (size.width === editor.width && size.height === editor.height)) return;
            if (!mobile) {
                dialogStyle.width = (size.width - 2) + "px";
                applyLayout();
            }
            Object.assign(editor, size);
            notify("size");
        });
        resizeObserver.observe(current);
        resizeObserver.observe(form);
        if (mobile) for (const field of form.querySelectorAll(fieldSelector)) resizeObserver.observe(field);
        page.addEventListener("pagehide", () => notify("closed"), { once: true });
        document.defaultView.addEventListener("pagehide", () => notify("closed"), { once: true });
        return { absenceEditorVisible: true, editorWidth: editor.width, editorHeight: editor.height };

        function applyLayout() {
            setLayout(current, dialogStyle);
            for (const part of parts) setLayout(part, partStyle);
        }

        function fitFormWidth() {
            const width = current.clientWidth;
            if (width <= 0) return;
            const fields = [...form.querySelectorAll(fieldSelector)].filter(visible);
            if (fields.length === 0) return;
            const { scrollLeft, scrollTop } = current;
            for (const part of content) setLayout(part, { zoom: "1" });
            const origin = current.getBoundingClientRect().left + current.clientLeft - current.scrollLeft;
            let left = Infinity;
            let right = 0;
            for (const field of fields) {
                const bounds = field.getBoundingClientRect();
                if (bounds.width <= 0 || bounds.height <= 0) continue;
                left = Math.min(left, bounds.left - origin);
                right = Math.max(right, bounds.right - origin);
            }
            // Mirror the form's left inset at its rightmost field. The title and pane can be wider.
            if (!Number.isFinite(left) || right <= left || right <= 0) return;
            formScale = width / (right + Math.max(0, left));
            for (const part of content) setLayout(part, { zoom: formScale.toFixed(4) });
            current.scrollLeft = scrollLeft;
            current.scrollTop = scrollTop;
            if (selectField && visible(selectField)) fitSelectMenu(selectField);
        }

        function styleSelectMenus() {
            // Dijit inserts these menus under body when opened. The dialog zoom does not reach them.
            const scope = 'body[data-fehlzeiten-mx-excuse-mobile]';
            const menu = `${scope} .dijitPopup > :is(.dijitSelectMenu,.dijitComboBoxMenu,.dijitMenuTable,[role="listbox"])`;
            const select = `${scope} #excuseForm select:not([multiple]):is(:not([size]), [size="1"])`;
            doc.body.setAttribute("data-fehlzeiten-mx-excuse-mobile", "");
            addLayout(doc, `
                ${menu} {
                    width: max-content !important;
                    min-width: min(var(--fehlzeiten-mx-select-width, 12em), var(--fehlzeiten-mx-select-limit, calc(100vw - 24px))) !important;
                    max-width: var(--fehlzeiten-mx-select-limit, calc(100vw - 24px)) !important;
                }
                ${menu} :is(.dijitMenuItemLabel,[role="option"]:not(tr)) {
                    box-sizing: border-box !important;
                    font-size: var(--fehlzeiten-mx-select-font, 16px) !important;
                    line-height: 1.25 !important;
                    min-height: 44px !important;
                    padding: 8px 12px !important;
                    white-space: normal !important;
                    overflow-wrap: anywhere !important;
                }
                ${menu} .dijitMenuItemLabel { height: 44px !important; }
                @supports (appearance: base-select) {
                    ${select}, ${select}::picker(select) { appearance: base-select; }
                    ${select}::picker(select) {
                        font-size: max(16px, 1em);
                        max-block-size: min(50dvh, 22em);
                        max-inline-size: calc(100vw - 2em);
                        overflow: auto;
                    }
                    ${select} option {
                        min-block-size: 44px;
                        padding: 8px 12px;
                        white-space: normal;
                        overflow-wrap: anywhere;
                    }
                }
            `);
        }

        function onSelectField(event) {
            const field = event.target?.closest?.('.dijitSelect,.dijitComboBox,select,[aria-haspopup="listbox"]');
            if (!field || !form.contains(field)) return;
            const focused = doc.activeElement;
            if (event.type === "pointerdown" && !field.contains(focused) &&
                focused?.matches('textarea,input:not([readonly]):is([type="text"],[type="number"],:not([type]))'))
                focused.blur();
            fitSelectMenu(field);
        }

        function fitSelectMenu(field) {
            selectField = field;
            const viewportWidth = doc.documentElement.clientWidth;
            const label = field.querySelector('.dijitSelectLabel') ?? field;
            const font = Number.parseFloat(page.getComputedStyle(label).fontSize) || 16;
            const { left, right, width } = field.getBoundingClientRect();
            const available = Math.min(viewportWidth, Math.max(right, viewportWidth - left));
            setLayout(doc.body, {
                "--fehlzeiten-mx-select-font": `${Math.max(16, font * formScale)}px`,
                "--fehlzeiten-mx-select-width": `${Math.ceil(width)}px`,
                "--fehlzeiten-mx-select-limit": `${Math.max(1, Math.floor(available) - 12)}px`
            });
        }

        function fitMobileViewport(surface) {
            // The embedded page and the Dijit dialog can both sit inside fixed-height clipping parents.
            const owner = surface.ownerDocument;
            for (let parent = surface.parentElement; parent; parent = parent.parentElement) {
                parent.setAttribute("data-fehlzeiten-mx-excuse-ancestor", "");
            }
            surface.setAttribute("data-fehlzeiten-mx-excuse-surface", "");
            addLayout(owner, `
                [data-fehlzeiten-mx-excuse-ancestor] {
                    overflow: visible !important; clip: auto !important; clip-path: none !important;
                    transform: none !important; translate: none !important; filter: none !important;
                    perspective: none !important; contain: none !important; will-change: auto !important;
                }
                html, body { margin: 0 !important; width: 100% !important; height: 100% !important; }
                html[data-fehlzeiten-mx-excuse-ancestor] { overflow: hidden !important; }
                iframe[data-fehlzeiten-mx-excuse-surface] {
                    display: block !important; position: fixed !important; inset: 0 !important;
                    width: 100% !important; height: 100% !important;
                    min-width: 0 !important; min-height: 0 !important;
                    max-width: none !important; max-height: none !important;
                    margin: 0 !important; padding: 0 !important; border: 0 !important;
                    box-sizing: border-box !important; z-index: 2147483647 !important;
                }
            `);
        }

        function setLayout(element, rules) {
            for (const [name, value] of Object.entries(rules)) {
                if (element.style.getPropertyValue(name) !== value || element.style.getPropertyPriority(name) !== "important")
                    element.style.setProperty(name, value, "important");
            }
        }

        function measure() {
            const { width, height } = current.getBoundingClientRect();
            if (width <= 0 || height <= 0) return null;
            // Include overflowing content and leave room for CSS-to-device-pixel rounding.
            return {
                width: Math.ceil(width + Math.max(0, current.scrollWidth - current.clientWidth)) + 2,
                height: Math.ceil(height + Math.max(0, current.scrollHeight - current.clientHeight)) + 2
            };
        }

        function onButton(event) {
            const button = event.target?.closest?.('button,[role="button"],input[type="submit"]');
            if (!button || !current.contains(button) || !enabled(button)) return;
            const label = clean(button.textContent || button.getAttribute("aria-label") || button.title || button.value).replace(/^●\s*/, "");
            if (/^speichern$/i.test(label)) onSave();
            if (mobile && (/^(schließen|abbrechen)$/i.test(label) || button.classList.contains("dijitDialogCloseIcon")))
                clearSaveRequest();
        }

        function onEditorKey(event) {
            if (event.key === "Escape" && current.contains(event.target)) clearSaveRequest();
        }

        function clearSaveRequest() {
            editor.saveRequested = false;
            editor.requestedStatus = null;
        }

        function onSave() {
            if (editor.saveRequested && !mobile) return;
            editor.saveRequested = true;
            if (mobile) editor.requestedStatus = selectedExcuseStatus();
            notify("save");
        }

        function selectedExcuseStatus() {
            const selections = new Set();
            for (const field of form.querySelectorAll('select, .dijitSelect[widgetid], [role="combobox"]')) {
                if (!visible(field)) continue;
                if (field.matches("select")) {
                    if ([...field.options].some(option => excuseStatus(option.text) === "entschuldigt"))
                        selections.add(excuseStatus(field.selectedOptions[0]?.text));
                    continue;
                }
                const select = widgetById(field.getAttribute("widgetid"), page);
                const options = Array.from(select?.getOptions?.() ?? []);
                const displayed = field.querySelector(".dijitSelectLabel")?.textContent;
                if (options.some(option => excuseStatus(option?.label) === "entschuldigt")) {
                    selections.add(excuseStatus(displayed) ?? excuseStatus(select.getOptions(select.get("value"))?.label));
                } else if (/status/i.test([field.id, field.querySelector('[name]')?.getAttribute("name"),
                    field.getAttribute("aria-label"),
                    doc.getElementById(field.getAttribute("aria-labelledby"))?.textContent].join(" "))) {
                    selections.add(excuseStatus(field.getAttribute("aria-valuetext") || displayed || field.textContent));
                }
            }
            selections.delete(null);
            return selections.size === 1 ? [...selections][0] : null;
        }

        function notify(action) {
            if (action === "closed") {
                if (editor.closed) return;
                editor.closed = true;
                observer.disconnect();
                resizeObserver.disconnect();
                doc.removeEventListener("click", onButton, true);
                if (mobile) {
                    doc.removeEventListener("keydown", onEditorKey, true);
                    form.removeEventListener("pointerdown", onSelectField, true);
                    form.removeEventListener("focusin", onSelectField, true);
                    doc.body?.removeAttribute("data-fehlzeiten-mx-excuse-mobile");
                }
                form.removeEventListener("submit", onSave);
            }
            // Only send the recognized status, dimensions and lifecycle signals.
            const message = { editorId: editor.id, action, saveRequested: editor.saveRequested,
                requestedStatus: editor.requestedStatus, width: editor.width, height: editor.height };
            if (mobile) globalThis.FehlzeitenMxEditor?.postMessage(JSON.stringify(message));
            else globalThis.chrome?.webview?.postMessage(message);
        }

        function addLayout(ownerDocument, rules) {
            const sheet = new ownerDocument.defaultView.CSSStyleSheet();
            sheet.replaceSync(rules);
            ownerDocument.adoptedStyleSheets = [...ownerDocument.adoptedStyleSheets, sheet];
        }
    }
    const dateMatches = dateInputs.map(matchesDate);
    if (configuringRange) {
        if (!state.hasDateInputs || request.waitForFormStamp === formStamp) return state;
        return dateMatches.every(Boolean) ? { ...state, rangeReady: true } : { ...state, changedField: changeDate() };
    }
    if (request.action === "readRoster") {
        const rangeReady = dateMatches.every(Boolean);
        return { ...state, rangeReady, students: rangeReady ? state.students : [] };
    }
    if (readingTimes) {
        if (!dateMatches.every(Boolean)) return { ...state, changedField: changeDate() };
        for (const [id, checked] of [['withAbsences1', !request.lateOnly], ['withLateness1', !!request.lateOnly],
            ['onlyExams1', false], ['onlyOpen1', false]].sort((a, b) => Number(b[1]) - Number(a[1]))) {
            const flag = form.querySelector(`input[type="checkbox"][id="${id}"]`);
            if (!flag || (flag.checked !== checked && flag.disabled)) return { ...state, notesUnavailable: true };
            if (flag.checked !== checked) {
                flag.click();
                return { ...state, changedField: id };
            }
        }
        const table = doc.getElementById('absenceTimesForm.absences');
        if (!table) {
            const text = clean(form.innerText);
            return /keine\s+(daten|einträge|ergebnisse|fehlzeiten)|0\s+elemente?\s+gefunden/i.test(text)
                ? { ...state, timesReady: true, times: [] } : state;
        }
        if (form.querySelector('.pagination,.pager,[class*="paging" i]')) return { ...state, notesUnavailable: true };
        const rows = [...table.rows];
        const header = rows.find(row => [...row.cells].some(cell => cell.tagName === 'TH'));
        if (!header) return { ...state, notesUnavailable: true };
        const labels = [...header.cells].map(cell => clean(cell.textContent).toLowerCase());
        const field = label => labels.indexOf(label);
        if (['schüler*innen', 'klasse', 'datum', 'zeit', 'fach', 'fehlstd.', 'fehlmin.', 'status'].some(label => field(label) < 0))
            return { ...state, notesUnavailable: true };
        const groupLabel = classSelect.selectedOptions[0].closest('optgroup')?.label ?? '';
        const groupIsClass = !/gruppe/i.test(groupLabel);
        const times = [];
        for (const row of rows.filter(row => row.cells.length === labels.length && row.cells[0].tagName === 'TD')) {
            const cell = label => clean(row.cells[field(label)]?.textContent);
            const name = cell('schüler*innen');
            const day = asIso(cell('datum'));
            const rowClass = cell('klasse');
            if (!name || !day || day < request.from || day > request.to || !rowClass ||
                (groupIsClass && rowClass.toLowerCase() !== clean(request.className).toLowerCase())) return { ...state, notesUnavailable: true };
            const time = /^(\d{1,2}:\d{2})\s*[-–]\s*(\d{1,2}:\d{2})$/.exec(cell('zeit'));
            times.push({ name, day, subject: cell('fach'), start: time?.[1] ?? '', end: time?.[2] ?? '',
                units: cell('fehlstd.'), minutes: cell('fehlmin.'), status: cell('status'), reason: cell('abwesenheitsgrund'),
                text: row.cells[field('text')]?.textContent?.trim() ?? '', counts: !row.cells[field('zählt')]?.querySelector('input[type="checkbox"]:not(:checked)') });
        }
        if (times.length === 0 && !/keine\s+(daten|einträge|ergebnisse|fehlzeiten)|0\s+elemente?\s+gefunden/i.test(clean(form.innerText)))
            return state;
        return { ...state, timesReady: true, times };
    }
    if (readingNotes) {
        if (!dateMatches.every(Boolean)) return { ...state, changedField: changeDate() };
        const table = doc.getElementById("absenceListForm.absences");
        if (!table) return state;
        const absenceNotes = readAbsenceNotes(table);
        return absenceNotes == null ? { ...state, notesUnavailable: true } : { ...state, notesReady: true, absenceNotes };
    }
    const isAbsence = request.kind === "Absences" || request.kind === "Lateness";
    const group = form.querySelector("select[name='absClassGroup']");
    const excuse = form.querySelector("select[name='classExcuseStatusId']");
    const perPeriod = [...(group?.options ?? [])].find(option => clean(option.text).toLowerCase() === "pro stunde");
    const statusLabel = request.excusedOnly ? /^\[\s*entschuldigt\s*\]$/i : /^[- ]*alle\b/i;
    const statusFilter = [...(excuse?.options ?? [])].find(option => !option.disabled && statusLabel.test(clean(option.text)));
    const flag = id => form.querySelector(`input[type="checkbox"][id="${id}"]`);
    const absenceFlag = flag("withAbsences1");
    const lateFlag = flag("withLateness1");
    const allStudentsFlag = flag("allStudents1");
    if (request.excusedOnly && !statusFilter) {
        return { error: "WebUntis bietet den Berichtsfilter «[entschuldigt]» nicht an." };
    }
    if (isAbsence && (!perPeriod || !statusFilter || !absenceFlag || !lateFlag || !allStudentsFlag)) {
        return { error: "Die Filter für den Fehlzeitenbericht sind unvollständig." };
    }
    const controls = [
        [absenceFlag, request.kind !== "Lateness", "Fehlzeiten", true],
        [lateFlag, request.kind !== "Absences", "Verspätungen", true],
        [allStudentsFlag, true, "Alle Schüler*innen", true],
        [flag("excludeNotCountingAbsences1"), false, "Nur zählende Abwesenheiten", true]
    ].sort((a, b) => Number(b[1]) - Number(a[1]));
    if (isAbsence) controls.push(
        [group, perPeriod.value, "Gruppierung nach Stunden", false],
        [excuse, statusFilter.value, "Entschuldigungsstatus", false],
        [flag("absClassSorted1"), false, "Sortierung der Fehlzeiten", false],
        [flag("classregReportForm.idseparateAbsentDays"), false, "Getrennte Abwesenheitstage", false]
    );
    const change = controls.find(([field, value]) => field &&
        (typeof value === "boolean" ? field.checked : field.value) !== value);
    const rangeReady = dateMatches.every(Boolean);
    const flagsReady = !change;
    const verified = { ...state, rangeReady, flagsReady };

    if (request.action === "configure") {
        if (!rangeReady) return { ...verified, changedField: changeDate(), reloadExpected: true };
        if (change) {
            const [field, value, changedField, reloadExpected] = change;
            if (field.disabled) return { error: "Die Berichtsoption «" + changedField + "» ist gesperrt." };
            if (typeof value === "boolean") field.click();
            else changeSelect(field, value);
            return { ...verified, changedField, reloadExpected };
        }
        return verified;
    }
    if (request.action !== "prepareExport" && request.action !== "exportFallback") {
        return { error: "Unbekannte Berichtsaktion." };
    }
    if (!rangeReady || !flagsReady) return { error: "WebUntis hat Zeitraum oder Berichtsfilter noch nicht bestätigt." };

    const row = [...form.querySelectorAll("tr")].find(tr => tr.cells.length > 0 &&
        clean(tr.cells[0].innerText || tr.cells[0].textContent) === reportName);
    const button = row?.querySelector('button[aria-label="CSV-Ausgabe"],[title="CSV-Ausgabe"]');
    if (!button || button.disabled || button.getAttribute("aria-disabled") === "true") {
        return { error: "Die CSV-Schaltfläche für „" + reportName + "“ ist nicht verfügbar." };
    }
    return exportButton(button, state);
}
