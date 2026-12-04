// The page side of the browser tools. BrowserPageScript wraps this function expression in a call:
// (function)(operation, arguments, code, host). It runs in the page's own world, so everything it reads is
// what the page chose to show, and it must answer synchronously with one JSON string.
(function (op, args, code, host) {
    'use strict';

    var KEY = '__beutlAgent';
    var HOOKED = '__beutlAgentHooked';
    var state = window[KEY];
    if (!state || state.v !== 1) {
        // Refs carry three letters of their own document, so a ref from a page the tab has left names nothing in
        // the next one instead of whatever got the same number there.
        var letters = '';
        for (var i = 0; i < 3; i++) letters += String.fromCharCode(97 + Math.floor(Math.random() * 26));
        state = { v: 1, next: 1, token: letters, byId: new Map(), ids: new WeakMap(), pending: {}, nextPending: 1 };
        try {
            Object.defineProperty(window, KEY, { value: state, configurable: true, enumerable: false, writable: true });
        } catch (e) {
            window[KEY] = state;
        }
    }

    // The host can know a frame by another number once its page has come back from the history. Refs given out now name
    // the new one.
    if (args && args.frameId && state.frameId !== args.frameId) {
        state.frameId = args.frameId;
        state.ids = new WeakMap();
    }

    // How long after an agent's action a dialog the page opens counts as an answer to that action.
    var DIALOG_WINDOW = 5000;
    // The longest piece of a line a page of the outline is made of. It is no longer than the smallest maxChars, so
    // a piece always fits, and it does not depend on maxChars, so a cursor means the same in every call.
    var PIECE_LIMIT = 1000;
    var MAX_NODES = 60000;
    var NAME_LIMIT = 120;
    var TEXT_LIMIT = 400;
    var ATTRIBUTE_LIMIT = 200;

    var SKIPPED = { SCRIPT: 1, STYLE: 1, NOSCRIPT: 1, TEMPLATE: 1, HEAD: 1, META: 1, LINK: 1, TITLE: 1, BASE: 1, PARAM: 1, SOURCE: 1, TRACK: 1 };
    var INTERACTIVE_ROLES = {
        button: 1, link: 1, checkbox: 1, radio: 1, tab: 1, menuitem: 1, menuitemcheckbox: 1, menuitemradio: 1,
        option: 1, 'switch': 1, textbox: 1, searchbox: 1, combobox: 1, listbox: 1, slider: 1, spinbutton: 1, treeitem: 1
    };
    var LANDMARK_ROLES = {
        navigation: 1, main: 1, banner: 1, contentinfo: 1, complementary: 1, form: 1, search: 1, dialog: 1,
        alertdialog: 1, alert: 1, region: 1, article: 1, menu: 1, tablist: 1, toolbar: 1
    };
    // Roles named by what they contain.
    var CONTENT_NAMED = {
        button: 1, link: 1, heading: 1, option: 1, tab: 1, menuitem: 1, menuitemcheckbox: 1, menuitemradio: 1,
        checkbox: 1, radio: 1, 'switch': 1, treeitem: 1, clickable: 1
    };
    var INTERACTIVE_SELECTOR = 'a[href],button,input:not([type=hidden]),select,textarea,summary,[onclick],'
        + '[contenteditable=""],[contenteditable=true],[tabindex]:not([tabindex="-1"]),[role=button],[role=link],'
        + '[role=checkbox],[role=radio],[role=tab],[role=menuitem],[role=option],[role=switch],[role=textbox],[role=combobox]';
    var TEXT_INPUTS = { text: 1, search: 1, email: 1, url: 1, tel: 1, password: 1, number: 1 };
    var BUTTON_INPUTS = { button: 1, submit: 1, reset: 1, image: 1 };

    // A page's alert, confirm and prompt would stop the page, and in some engines the whole tab, until somebody
    // answers. One opened right after an agent's action is the agent's to answer: it is recorded and answered at
    // once, as cancelled unless handleDialog said otherwise. Any other still reaches the user, and so does one
    // that follows the user's own click or key press, which script events never look like.
    function installDialogs() {
        if (!state.dialogs) {
            state.dialogs = [];
            state.nextAnswer = null;
            state.answer = null;
            state.lastAction = 0;
            state.lastUserInput = 0;
        }
        hookWindow(window);
    }

    // A frame has its own alert, confirm and prompt, and its input events never reach the page around it, so each
    // frame the tools can reach is hooked too. The mark is on the window itself: a frame that loads another page
    // gets a new window, which is hooked again.
    function hookWindow(view) {
        if (!Object.prototype.hasOwnProperty.call(view, HOOKED)) {
            Object.defineProperty(view, HOOKED, { value: true });
            hookInput(view);
            ['alert', 'confirm', 'prompt'].forEach(function (name) { hookDialog(view, name); });
        }
        var frames = view.document.querySelectorAll('iframe,frame');
        for (var i = 0; i < frames.length; i++) {
            try {
                if (frames[i].contentDocument) hookWindow(frames[i].contentWindow);
            } catch (e) { /* a frame of another site, which the tools do not reach */ }
        }
    }

    function hookInput(view) {
        // The end of a press counts as well: a click the user began before an agent's action runs its handler after it.
        ['pointerdown', 'pointerup', 'mousedown', 'mouseup', 'click', 'keydown', 'keyup', 'touchstart', 'touchend'].forEach(function (type) {
            view.addEventListener(type, function (event) {
                if (!event.isTrusted) return;
                state.lastUserInput = Date.now();
                // The user has taken over; an answer the agent chose is for neither what they do nor what comes after.
                state.answer = null;
                state.nextAnswer = null;
            }, true);
        });
    }

    function hookDialog(view, name) {
        var original = view[name];
        if (typeof original !== 'function') return;
        view[name] = function (message, value) {
            if (Date.now() - state.lastAction > DIALOG_WINDOW || state.lastUserInput >= state.lastAction)
                return original.apply(view, arguments);
            var text = String(message === undefined ? '' : message);
            // The answer the agent chose is for the dialog it named, once.
            var answer = state.answer;
            if (answer && answer.message && text.indexOf(answer.message) < 0) answer = null;
            else state.answer = null;
            var accepted = name === 'alert' || !!(answer && answer.accept);
            if (state.dialogs.length < 20) state.dialogs.push({ type: name, message: clip(text, 500), accepted: accepted });
            if (name === 'alert') return undefined;
            if (name === 'confirm') return accepted;
            if (!accepted) return null;
            return answer.text != null ? String(answer.text) : (value == null ? '' : String(value));
        };
    }

    // Starts an agent's action. The answer handleDialog chose belongs to this action alone: an action that
    // opens no dialog uses it up, so it cannot say OK to a dialog of some later action. sameAction continues
    // the action of the call before, as the Enter after typing does.
    function agentActs(sameAction) {
        installDialogs();
        state.lastAction = Date.now();
        if (!sameAction) {
            state.answer = state.nextAnswer;
            state.nextAnswer = null;
        }
    }

    // Adds the dialogs answered since the last result that reported them.
    function takeDialogs(result) {
        if (state.dialogs && state.dialogs.length) {
            result.dialogs = state.dialogs;
            state.dialogs = [];
        }
        return result;
    }

    function handleDialog(a) {
        installDialogs();
        state.nextAnswer = { accept: !!a.accept, text: a.promptText, message: a.message ? String(a.message) : null };
        return takeDialogs({ page: pageInfo() });
    }

    function forgetAnswer() {
        state.answer = null;
        state.nextAnswer = null;
        return {};
    }

    var CONSOLE_LEVELS = { error: 0, warn: 1, info: 2, log: 2, debug: 3 };
    var CONSOLE_LIMIT = 200;
    var CONSOLE_TEXT_LIMIT = 1000;

    function ownValue(value, key) {
        var property = Object.getOwnPropertyDescriptor(value, key);
        return property && 'value' in property ? property.value : undefined;
    }

    // What a value looks like in the console, in short. The getters of an object stay unread, since to write it to the
    // console must not change the page.
    function preview(value, depth) {
        if (typeof value === 'string') return depth ? JSON.stringify(clip(value, ATTRIBUTE_LIMIT)) : value;
        if (typeof value === 'function') return 'function ' + String(ownValue(value, 'name') || '');
        if (value === null || typeof value !== 'object') return String(value);
        if (value instanceof Error) {
            // In some engines the stack begins with what the error says, in others without it.
            var said = String(value);
            return !value.stack ? said : value.stack.indexOf(said) >= 0 ? value.stack : said + '\n' + value.stack;
        }
        if (value instanceof Element) {
            // A form's fields can stand in for its own properties.
            var id = Element.prototype.getAttribute.call(value, 'id');
            return '<' + Object.getOwnPropertyDescriptor(Element.prototype, 'localName').get.call(value) + (id ? ' id=' + JSON.stringify(id) : '') + '>';
        }
        var list = Array.isArray(value);
        if (depth > 1) return list ? '[…]' : '{…}';
        var keys = Object.keys(value);
        var parts = keys.slice(0, 10).map(function (key) {
            var property = Object.getOwnPropertyDescriptor(value, key);
            return (list ? '' : key + ': ') + (property && 'value' in property ? preview(property.value, depth + 1) : '…');
        });
        if (keys.length > 10) parts.push('…');
        return (list ? '[' : '{') + parts.join(', ') + (list ? ']' : '}');
    }

    function consoleText(values) {
        values = Array.prototype.slice.call(values);
        if (typeof values[0] === 'string' && values[0].indexOf('%') >= 0) {
            var format = values.shift();
            values.unshift(format.replace(/%([sdifoOc%])/g, function (match, kind) {
                if (kind === '%') return '%';
                if (!values.length) return match;
                var value = values.shift();
                return kind === 'c' ? '' : preview(value, 0);
            }));
        }
        return clip(values.map(function (value) { return preview(value, 0); }).join(' '), CONSOLE_TEXT_LIMIT);
    }

    // Records what the page writes to its console from now on. It is not done to every page the user opens: a site can
    // take a changed console for a sign of a robot. What goes wrong before is in __beutlErrors, which changes nothing.
    function hookConsole() {
        if (state.console) return;
        state.console = [];
        Object.keys(CONSOLE_LEVELS).forEach(function (name) {
            var original = console[name];
            if (typeof original !== 'function') return;
            function write() {
                try {
                    state.console.push({ level: name === 'warn' ? 'warning' : name === 'log' ? 'info' : name, rank: CONSOLE_LEVELS[name], text: consoleText(arguments), source: null, time: Date.now() });
                    if (state.console.length > CONSOLE_LIMIT) state.console.shift();
                } catch (e) { /* what cannot be shown is left out */ }
                return original.apply(this, arguments);
            }
            // A page can have closed its console to changes. What it writes is then not recorded.
            try { console[name] = write; } catch (e) { /* see above */ }
        });
    }

    // A script of the agent's that is no expression fails to parse as one first, which some engines count as an error of the
    // page. The agent's part of the script comes after this library, so the error is on a line past its end.
    function forgetParseErrors(libraryLines) {
        var errors = window.__beutlErrors || [];
        for (var i = errors.length - 1; i >= 0; i--) {
            var line = /:(\d+)$/.exec(errors[i].source || '');
            if (line && Number(line[1]) >= libraryLines && /SyntaxError/.test(errors[i].text) && Date.now() - errors[i].time < 2000) errors.splice(i, 1);
        }
    }

    function consoleMessages(a) {
        var now = Date.now();
        var query = a.query ? String(a.query).toLowerCase() : '';
        var errors = (window.__beutlErrors || []).map(function (error) {
            return { level: 'error', rank: 0, text: String(error.text), source: error.source || null, time: error.time };
        });
        var found = errors.concat(state.console).filter(function (item) {
            return item.rank <= a.rank && (!query || item.text.toLowerCase().indexOf(query) >= 0);
        });
        found.reverse().sort(function (x, y) { return y.time - x.time; });
        var shown = [];
        var length = 0;
        for (var i = 0; i < found.length && shown.length < (a.limit | 0); i++) {
            length += found[i].text.length;
            if (shown.length && length > (a.maxChars | 0)) break;
            shown.push({
                level: found[i].level, text: found[i].text, source: found[i].source,
                secondsAgo: Math.max(0, Math.round((now - found[i].time) / 100) / 10)
            });
        }
        return { page: pageInfo(), messages: shown, total: found.length };
    }

    function waitProbe(a) {
        var result = { page: pageInfo(), matched: null };
        var shown = collapse(document.body ? document.body.innerText : '').toLowerCase();
        if (a.text && shown.indexOf(collapse(a.text).toLowerCase()) >= 0) {
            result.matched = 'text';
        } else if (a.textGone && shown.indexOf(collapse(a.textGone).toLowerCase()) < 0) {
            result.matched = 'textGone';
        } else if (a.selector) {
            var found;
            try {
                found = document.querySelector(a.selector);
            } catch (e) {
                throw fail('invalid_selector', 'The selector is not valid CSS: ' + e.message);
            }
            if (found) {
                result.matched = 'selector';
                result.element = describe(found).line;
            }
        }
        return result;
    }

    function fail(code, message) {
        var error = new Error(message);
        error.beutlCode = code;
        return error;
    }

    function collapse(text) {
        return String(text == null ? '' : text).replace(/\s+/g, ' ').trim();
    }

    // Half a character, which a page can hold and a cut can leave, is escaped by JSON.stringify and refused by the host.
    function answerText(result) {
        // An escaped backslash is matched first, so text that spells such an escape out stays as it is.
        return JSON.stringify(result).replace(/\\(\\|ud[89a-f][0-9a-f]{2})/gi, function (match, escaped) {
            return escaped === '\\' ? match : '\\ufffd';
        });
    }

    function clip(text, limit) {
        return text.length > limit ? text.slice(0, limit) + '…' : text;
    }

    function quote(text, limit) {
        return JSON.stringify(clip(collapse(text), limit));
    }

    function viewOf(el) {
        return el.ownerDocument.defaultView || window;
    }

    function styleOf(el) {
        return viewOf(el).getComputedStyle(el);
    }

    function refOf(el) {
        var id = state.ids.get(el);
        if (!id) {
            // A frame of another site runs this script by itself. The host finds it again by the number it gave the frame.
            id = (args.frameId ? 'f' + args.frameId : '') + 'e' + state.next++ + state.token;
            state.ids.set(el, id);
            state.byId.set(id, typeof WeakRef === 'function' ? new WeakRef(el) : { deref: function () { return el; } });
        }
        return id;
    }

    function resolve(ref) {
        var holder = state.byId.get(ref);
        var el = holder && holder.deref();
        if (!el || !el.isConnected) {
            if (holder) state.byId.delete(ref);
            throw fail('stale_ref', 'Element ' + ref + ' is no longer on the page.');
        }
        return el;
    }

    function inputType(el) {
        return (el.getAttribute('type') || 'text').toLowerCase();
    }

    function isOtherSiteFrame(el) {
        if (el.tagName !== 'IFRAME' && el.tagName !== 'FRAME') return false;
        try {
            return !el.contentDocument && !!el.contentWindow;
        } catch (e) {
            return true;
        }
    }

    // Which frame of the tab a window is: its place in each window around it, from the outside in. A window can be
    // counted and compared from any site.
    function framePath(view) {
        var path = [];
        for (; view !== view.top; view = view.parent) {
            var index = 0;
            while (index < view.parent.length && view.parent[index] !== view) index++;
            path.unshift(index);
        }
        return path;
    }

    // The operations that go on inside a frame of another site when they are for the frame itself, or a point in it.
    var FRAME_OPERATIONS = { readPage: 1, find: 1, requests: 1, click: 1, hover: 1, type: 1, pressKey: 1, scroll: 1, downloadTarget: 1, fill: 1 };

    // Where an operation goes on, when that is a frame this script does not reach into. The host runs it there.
    function redirect(op, a) {
        if (!FRAME_OPERATIONS[op]) return null;
        var el = null;
        var point = null;
        if (a.ref) {
            // A ref alone asks to bring the frame into view, which is the page's part.
            if (op !== 'scroll' || a.direction || a.to) el = resolve(a.ref);
        } else if (typeof a.x === 'number' && typeof a.y === 'number') {
            var hit = elementAt(a.x, a.y);
            el = hit.el;
            if (el && isOtherSiteFrame(el)) point = pointInFrame(el, hit.point);
        } else if (op === 'type' || op === 'pressKey') {
            el = focusedIn(document);
        }
        if (!el || !isOtherSiteFrame(el)) return null;
        if (a.ref && (/^(click|hover|type|pressKey|fill)$/.test(op) || (op === 'downloadTarget' && !a.pageOnly)))
            throw fail('unsupported_element', 'This is a frame of another site. Read it with browser_read_page and its ref, and use a ref from there.');
        return { path: framePath(el.contentWindow), x: point && point.x, y: point && point.y };
    }

    function roleOf(el) {
        var explicit = el.getAttribute('role');
        if (explicit) {
            explicit = explicit.trim().split(/\s+/)[0].toLowerCase();
            if (explicit && explicit !== 'presentation' && explicit !== 'none' && explicit !== 'generic') return explicit;
        }
        switch (el.tagName) {
            case 'A': return el.hasAttribute('href') ? 'link' : null;
            case 'BUTTON': case 'SUMMARY': return 'button';
            case 'INPUT': {
                var type = inputType(el);
                if (type === 'hidden') return null;
                if (type === 'checkbox' || type === 'radio') return type;
                if (BUTTON_INPUTS[type]) return 'button';
                if (type === 'range') return 'slider';
                if (type === 'search') return 'searchbox';
                if (type === 'file') return 'filechooser';
                return 'textbox';
            }
            case 'TEXTAREA': return 'textbox';
            case 'SELECT': return el.multiple ? 'listbox' : 'combobox';
            case 'OPTION': return 'option';
            case 'IMG': return 'image';
            case 'H1': case 'H2': case 'H3': case 'H4': case 'H5': case 'H6': return 'heading';
            case 'NAV': return 'navigation';
            case 'MAIN': return 'main';
            case 'HEADER': return 'banner';
            case 'FOOTER': return 'contentinfo';
            case 'ASIDE': return 'complementary';
            case 'FORM': return 'form';
            case 'ARTICLE': return 'article';
            case 'SECTION': return el.hasAttribute('aria-label') || el.hasAttribute('aria-labelledby') ? 'region' : null;
            case 'DIALOG': return 'dialog';
            case 'IFRAME': return 'iframe';
            case 'VIDEO': return 'video';
            case 'AUDIO': return 'audio';
            case 'CANVAS': return 'canvas';
            case 'svg': return 'image';
            default: return null;
        }
    }

    function isInteractive(el, role, style) {
        if (role && INTERACTIVE_ROLES[role]) return true;
        if (role === 'filechooser') return true;
        if ((el.tagName === 'VIDEO' || el.tagName === 'AUDIO') && el.hasAttribute('controls')) return true;
        if (el.isContentEditable && !(el.parentElement && el.parentElement.isContentEditable)) return true;
        if (el.hasAttribute('onclick')) return true;
        var tabIndex = el.getAttribute('tabindex');
        if (tabIndex !== null && tabIndex !== '-1') return true;
        // A pointer cursor marks what a script makes clickable. Around a link or a control it is only their wrapper.
        if (style.cursor === 'pointer') {
            var parent = el.parentElement;
            return (!parent || styleOf(parent).cursor !== 'pointer') && !hasInteractiveDescendant(el);
        }
        return false;
    }

    function textOf(el) {
        var text = el.innerText;
        if (text == null) text = el.textContent;
        return collapse(text);
    }

    function nameOf(el, role, contentNamed) {
        var label = el.getAttribute('aria-label');
        if (label && label.trim()) return label;
        var labelledBy = el.getAttribute('aria-labelledby');
        if (labelledBy) {
            var joined = collapse(labelledBy.split(/\s+/).map(function (id) {
                var target = el.ownerDocument.getElementById(id);
                return target ? textOf(target) : '';
            }).join(' '));
            if (joined) return joined;
        }
        var tag = el.tagName;
        if (tag === 'IMG' || tag === 'AREA') return el.getAttribute('alt') || el.getAttribute('title') || '';
        if (tag === 'svg') {
            var title = el.querySelector('title');
            return title ? collapse(title.textContent) : '';
        }
        if (tag === 'INPUT' && BUTTON_INPUTS[inputType(el)])
            return el.value || el.getAttribute('alt') || el.getAttribute('title') || inputType(el);
        if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
            var fromLabel = el.labels && el.labels.length ? textOf(el.labels[0]) : '';
            return fromLabel || el.getAttribute('placeholder') || el.getAttribute('title') || el.getAttribute('name') || '';
        }
        if (tag === 'IFRAME') return el.getAttribute('title') || el.getAttribute('name') || '';
        if (contentNamed) {
            var text = textOf(el);
            if (text) return text;
        }
        return el.getAttribute('title') || '';
    }

    function sensitiveKind(el) {
        if (el.tagName === 'INPUT' && inputType(el) === 'password') return 'a password';
        var autocomplete = (el.getAttribute('autocomplete') || '').toLowerCase();
        if (/(^|\s)(current-password|new-password|one-time-code)(\s|$)/.test(autocomplete)) return 'a password or sign-in code';
        if (/(^|\s)cc-[a-z-]+(\s|$)/.test(autocomplete)) return 'payment card details';
        return null;
    }

    // Links within the site are most of a page's outline, so they are written from the path on.
    function shortAddress(address) {
        try {
            var url = new URL(address);
            return url.origin === location.origin ? url.pathname + url.search + url.hash : address;
        } catch (e) {
            return address;
        }
    }

    function attributesOf(el, role) {
        var parts = [];
        var tag = el.tagName;
        if (role === 'heading') {
            var level = /^H[1-6]$/.test(tag) ? tag.charAt(1) : el.getAttribute('aria-level');
            if (level) parts.push('level=' + level);
        }
        if (tag === 'A' && el.hasAttribute('href')) parts.push('href=' + quote(shortAddress(el.href), ATTRIBUTE_LIMIT));
        if (tag === 'INPUT') {
            var type = inputType(el);
            if (type !== 'text') parts.push('type=' + type);
            if (type === 'checkbox' || type === 'radio') {
                if (el.checked) parts.push('checked');
            } else if (!BUTTON_INPUTS[type] && type !== 'file') {
                if (el.value) parts.push('value=' + (sensitiveKind(el) ? '"•••"' : quote(el.value, ATTRIBUTE_LIMIT)));
                var placeholder = el.getAttribute('placeholder');
                if (placeholder && !el.value) parts.push('placeholder=' + quote(placeholder, NAME_LIMIT));
            }
        } else if (tag === 'TEXTAREA') {
            if (el.value) parts.push('value=' + (sensitiveKind(el) ? '"•••"' : quote(el.value, ATTRIBUTE_LIMIT)));
        } else if (tag === 'SELECT') {
            var options = [];
            for (var i = 0; i < el.options.length && i < 30; i++) {
                var option = el.options[i];
                options.push((option.selected ? '*' : '') + clip(collapse(option.label || option.text), 60));
            }
            if (el.options.length > 30) options.push('…');
            parts.push('options=' + JSON.stringify(options));
        } else if (tag === 'IMG' || tag === 'VIDEO' || tag === 'AUDIO' || tag === 'IFRAME') {
            var source = el.currentSrc || el.src;
            if (source && source.slice(0, 5) !== 'data:') parts.push('src=' + quote(shortAddress(source), ATTRIBUTE_LIMIT));
            if (isOtherSiteFrame(el)) parts.push('other-site');
        }
        var ariaChecked = el.getAttribute('aria-checked');
        if (ariaChecked === 'true') parts.push('checked');
        var expanded = el.getAttribute('aria-expanded');
        if (expanded) parts.push('expanded=' + expanded);
        if (el.getAttribute('aria-selected') === 'true') parts.push('selected');
        if (el.getAttribute('aria-current') && el.getAttribute('aria-current') !== 'false') parts.push('current');
        if (el.disabled || el.getAttribute('aria-disabled') === 'true') parts.push('disabled');
        if (el.ownerDocument.activeElement === el) parts.push('focused');
        return parts;
    }

    function hasInteractiveDescendant(el) {
        return !!el.querySelector(INTERACTIVE_SELECTOR) || !!el.shadowRoot;
    }

    // One outline line of an element: role, name, ref, attributes.
    function describe(el, style) {
        style = style || styleOf(el);
        var role = roleOf(el);
        var interactive = isInteractive(el, role, style);
        var shown = role || (interactive ? (el.isContentEditable ? 'textbox' : 'clickable') : el.tagName.toLowerCase());
        var contentNamed = !!CONTENT_NAMED[shown] && !(shown === 'clickable' && hasInteractiveDescendant(el));
        var name = collapse(nameOf(el, role, contentNamed));
        var line = shown;
        if (name) line += ' ' + JSON.stringify(clip(name, NAME_LIMIT));
        line += ' [' + refOf(el) + ']';
        var attributes = attributesOf(el, role);
        if (attributes.length) line += ' ' + attributes.join(' ');
        return { line: line, name: name, role: shown, contentNamed: contentNamed && !!name, interactive: interactive };
    }

    function childrenOf(el) {
        if (el.shadowRoot) return el.shadowRoot.childNodes;
        if (el.tagName === 'SLOT') {
            var assigned = el.assignedNodes({ flatten: true });
            if (assigned.length) return assigned;
        }
        return el.childNodes;
    }

    function intersectsViewport(el) {
        var rect = el.getBoundingClientRect();
        if (rect.width === 0 && rect.height === 0) return null;
        var view = viewOf(el);
        return rect.bottom > 0 && rect.right > 0 && rect.top < view.innerHeight && rect.left < view.innerWidth;
    }

    // Walks the page into entries: { depth, line, el, text } where text entries carry the block that holds them.
    function collect(root, options) {
        var entries = [];
        var buffer = '';
        var bufferBlock = null;
        var visited = 0;
        var truncated = false;
        var includeText = options.mode !== 'interactive';

        function flush(depth) {
            var text = collapse(buffer);
            var block = bufferBlock;
            buffer = '';
            bufferBlock = null;
            if (text && includeText) entries.push({ depth: depth, text: text, el: block });
        }

        function walkChildren(el, depth, frames, visible) {
            var nodes = childrenOf(el);
            for (var i = 0; i < nodes.length; i++) walk(nodes[i], depth, el, frames, visible);
        }

        function push(depth, el, described) {
            entries.push({
                depth: depth, line: described.line, el: el, role: described.role, name: described.name,
                interactive: described.interactive
            });
        }

        function walk(node, depth, parent, frames, parentVisible) {
            if (truncated) return;
            if (++visited > MAX_NODES) {
                truncated = true;
                return;
            }
            if (node.nodeType === 3) {
                if (!parentVisible) return;
                if (node.nodeValue && /\S/.test(node.nodeValue)) {
                    buffer += node.nodeValue;
                    if (!bufferBlock) bufferBlock = parent;
                } else if (buffer) {
                    buffer += ' ';
                }
                return;
            }
            if (node.nodeType !== 1) return;
            var el = node;
            var tag = el.tagName;
            if (SKIPPED[tag]) return;
            if (tag === 'BR') {
                buffer += ' ';
                return;
            }
            if (el.hidden || el.getAttribute('aria-hidden') === 'true') return;
            var style = styleOf(el);
            if (style.display === 'none') return;
            // A hidden element can still hold children that turn visibility back on.
            var visible = style.visibility === 'visible';
            var cell = tag === 'TD' || tag === 'TH';
            var block = !cell && !/^(inline|contents|table-cell)/.test(style.display);
            if (block) flush(depth);
            else if (cell && buffer) buffer += ' | ';

            var role = roleOf(el);
            var interactive = visible && isInteractive(el, role, style);
            var emit = visible && (interactive || role === 'heading' || role === 'image' || role === 'iframe'
                || role === 'video' || role === 'audio' || role === 'canvas' || !!(role && LANDMARK_ROLES[role]));
            if (emit && tag === 'svg' && !interactive && !el.getAttribute('aria-label') && !el.querySelector('title')) emit = false;
            if (emit && options.viewportOnly && !frames && intersectsViewport(el) === false) emit = false;
            if (emit && options.mode === 'interactive' && !interactive) emit = false;
            if (emit && options.mode === 'text' && role !== 'heading') emit = false;

            if (tag === 'svg' || tag === 'VIDEO' || tag === 'AUDIO' || tag === 'CANVAS' || tag === 'SELECT' || tag === 'TEXTAREA'
                || tag === 'INPUT' || tag === 'IMG') {
                if (emit) {
                    flush(depth);
                    push(depth, el, describe(el, style));
                }
                return;
            }

            var described = null;
            if (emit) {
                flush(depth);
                described = describe(el, style);
                push(depth, el, described);
            }
            var inner = emit ? depth + 1 : depth;
            if (tag === 'IFRAME') {
                if (options.viewportOnly && !frames && intersectsViewport(el) === false) return;
                var frame = null;
                try { frame = el.contentDocument; } catch (e) { frame = null; }
                if (frame && frame.body) {
                    walkChildren(frame.body, inner, true, true);
                    flush(inner);
                }
            } else if (tag === 'DETAILS' && !el.open) {
                // A closed disclosure renders its summary only.
                var summary = el.querySelector(':scope > summary');
                if (summary) walk(summary, inner, el, frames, visible);
                flush(inner);
            } else if (!described || !described.contentNamed || hasInteractiveDescendant(el)) {
                walkChildren(el, inner, frames, visible);
                if (emit || block) flush(inner);
            }
        }

        if (root.nodeType === 9) root = root.body || root.documentElement;
        if (root) {
            walk(root, 0, root.parentElement, false, true);
            flush(0);
        }
        return { entries: entries, truncated: truncated };
    }

    function inViewportRect(el) {
        var rect = el.getBoundingClientRect();
        var view = viewOf(el);
        return rect.width > 0 && rect.height > 0 && rect.bottom > 0 && rect.right > 0
            && rect.top < view.innerHeight && rect.left < view.innerWidth;
    }

    // Leaves out what is nested deeper, and counts it on the entry it is in.
    function limitDepth(entries, depth) {
        var shown = [];
        entries.forEach(function (entry) {
            var last = shown[shown.length - 1];
            if (entry.depth <= depth || !last) shown.push(entry);
            else last.inside = (last.inside || 0) + 1;
        });
        return shown;
    }

    // Where an element is in the viewport, for a click at a point or a place in a screenshot. One that an area around it
    // has scrolled out of sight is nowhere.
    function boxOf(el) {
        var box = viewportRect(el);
        var left = Math.round(box.left);
        var top = Math.round(box.top);
        var width = Math.round(box.right) - left;
        var height = Math.round(box.bottom) - top;
        return width > 0 && height > 0 ? ' box=' + [left, top, width, height].join(',') : '';
    }

    function formatEntry(entry, mode, boxes) {
        var indent = new Array(entry.depth + 1).join('  ');
        var inside = entry.inside ? ' (+' + entry.inside + ' inside)' : '';
        if (entry.line) {
            if (mode !== 'text') return indent + entry.line + (boxes ? boxOf(entry.el) : '') + inside;
            return '#' + ' ' + (entry.name || '');
        }
        if (mode === 'text') return entry.text;
        var text = entry.text;
        if (text.length > TEXT_LIMIT) text = text.slice(0, TEXT_LIMIT) + '… (+' + (text.length - TEXT_LIMIT) + ' more characters; read with mode "text")';
        return indent + 'text ' + JSON.stringify(text) + inside;
    }

    function pageInfo() {
        var scroller = document.scrollingElement || document.documentElement;
        return {
            url: location.href,
            title: document.title,
            readyState: document.readyState,
            scrollX: Math.round(window.scrollX),
            scrollY: Math.round(window.scrollY),
            viewportWidth: window.innerWidth,
            viewportHeight: window.innerHeight,
            pageWidth: scroller ? scroller.scrollWidth : 0,
            pageHeight: scroller ? scroller.scrollHeight : 0
        };
    }

    // Cuts a line into pieces, never between the two halves of one character.
    function piecesOf(line) {
        var pieces = [];
        var from = 0;
        do {
            var to = Math.min(from + PIECE_LIMIT, line.length);
            if (to < line.length && line.charCodeAt(to - 1) >= 0xD800 && line.charCodeAt(to - 1) <= 0xDBFF) to--;
            pieces.push({ text: line.slice(from, to), continues: from > 0 });
            from = to;
        } while (from < line.length);
        return pieces;
    }

    function readPage(a) {
        var mode = a.mode || 'all';
        var root = a.ref ? resolve(a.ref) : document;
        var collected = collect(root, { mode: mode, viewportOnly: !!a.viewportOnly });
        var entries = collected.entries;
        if (a.viewportOnly) {
            entries = entries.filter(function (entry) {
                return entry.line || !entry.el || entry.el.ownerDocument !== document || inViewportRect(entry.el);
            });
        }
        if (typeof a.depth === 'number' && mode !== 'text') entries = limitDepth(entries, a.depth);
        var start = Math.max(0, a.cursor | 0);
        var limit = a.maxChars | 0;
        var pieces = [];
        entries.forEach(function (entry) { pieces.push.apply(pieces, piecesOf(formatEntry(entry, mode, a.boxes))); });
        var content = '';
        var index = start;
        for (; index < pieces.length; index++) {
            var piece = pieces[index];
            // A long line goes on where the part before it stopped, with no line break inside it.
            var added = (index > start && !piece.continues ? '\n' : '') + piece.text;
            if (index > start && content.length + added.length > limit) break;
            content += added;
        }
        return {
            page: pageInfo(),
            content: content,
            cursor: start,
            nextCursor: index < pieces.length ? index : null,
            totalLines: pieces.length,
            truncated: collected.truncated
        };
    }

    function rectOf(el) {
        var rect = el.getBoundingClientRect();
        return { x: Math.round(rect.left), y: Math.round(rect.top), width: Math.round(rect.width), height: Math.round(rect.height) };
    }

    function match(el, line) {
        return { ref: refOf(el), element: line, rect: rectOf(el), inViewport: el.ownerDocument === document && inViewportRect(el) };
    }

    function find(a) {
        var limit = a.limit | 0;
        var matches = [];
        var total = 0;
        var root = a.ref ? resolve(a.ref) : document;
        if (a.selector) {
            var found;
            try {
                found = root.querySelectorAll(a.selector);
            } catch (e) {
                throw fail('invalid_selector', 'The selector is not valid CSS: ' + e.message);
            }
            total = found.length;
            for (var i = 0; i < found.length && matches.length < limit; i++) matches.push(match(found[i], describe(found[i]).line));
            return { page: pageInfo(), matches: matches, total: total };
        }
        var query = collapse(a.query).toLowerCase();
        if (!query) throw fail('invalid_argument', 'query must not be empty.');
        var entries = collect(root, { mode: 'all' }).entries;
        var seen = new Set();
        var interactive = [];
        var other = [];
        // An address or a value that holds the text counts for less than a name that does.
        var byAttribute = [];
        entries.forEach(function (entry) {
            var haystack = (entry.line ? entry.line.replace(/ \[(f\d+)?e\d+[a-z]{3}\]/, '') : entry.text).toLowerCase();
            var position = haystack.indexOf(query);
            if (position < 0 || !entry.el || seen.has(entry.el)) return;
            seen.add(entry.el);
            total++;
            if (entry.line) {
                var named = (entry.name || '').toLowerCase().indexOf(query) >= 0;
                (!named ? byAttribute : entry.interactive ? interactive : other).push({ el: entry.el, line: entry.line });
            } else {
                var from = Math.max(0, position - 80);
                var snippet = (from > 0 ? '…' : '') + entry.text.slice(from, position + query.length + 120)
                    + (position + query.length + 120 < entry.text.length ? '…' : '');
                other.push({ el: entry.el, line: 'text ' + JSON.stringify(snippet) + ' [' + refOf(entry.el) + ']' });
            }
        });
        interactive.concat(other, byAttribute).slice(0, limit).forEach(function (item) { matches.push(match(item.el, item.line)); });
        return { page: pageInfo(), matches: matches, total: total };
    }

    function deepElementFromPoint(doc, x, y) {
        var el = doc.elementFromPoint(x, y);
        while (el && el.shadowRoot) {
            var inner = el.shadowRoot.elementFromPoint(x, y);
            if (!inner || inner === el) break;
            el = inner;
        }
        return el;
    }

    // A point of a frame element as the frame's own viewport counts it.
    function pointInFrame(frame, point) {
        var inner = innerBox(frame);
        var style = styleOf(frame);
        return {
            x: (point.x - inner.left) / inner.scaleX - (parseFloat(style.paddingLeft) || 0),
            y: (point.y - inner.top) / inner.scaleY - (parseFloat(style.paddingTop) || 0)
        };
    }

    // The element at a point of the viewport, looked for in the frames of the same site too, and the point in its document.
    function elementAt(x, y) {
        var point = { x: x, y: y };
        var el = deepElementFromPoint(document, x, y);
        while (el && (el.tagName === 'IFRAME' || el.tagName === 'FRAME') && !isOtherSiteFrame(el) && el.contentDocument) {
            var inside = pointInFrame(el, point);
            var next = deepElementFromPoint(el.contentDocument, inside.x, inside.y);
            if (!next) break;
            el = next;
            point = inside;
        }
        return { el: el, point: point };
    }

    function focusedIn(doc) {
        var active = doc.activeElement;
        // A shadow root and a frame have a focus of their own; a frame of another site does not show it.
        for (var inner = active; inner;) {
            active = inner;
            inner = (active.shadowRoot && active.shadowRoot.activeElement)
                || (active.tagName === 'IFRAME' && active.contentDocument && active.contentDocument.activeElement);
        }
        return active || doc.body;
    }

    function refuseSensitive(el) {
        var kind = sensitiveKind(el);
        if (kind) throw fail('sensitive_field', 'This field takes ' + kind + '. The agent does not type it; ask the user to enter it in the browser tab.');
    }

    function targetOf(a, allowFocused) {
        if (a.ref) return { el: resolve(a.ref), point: null };
        if (typeof a.x === 'number' && typeof a.y === 'number') {
            var hit = elementAt(a.x, a.y);
            if (!hit.el) throw fail('no_element', 'There is no element at (' + a.x + ', ' + a.y + ').');
            return hit;
        }
        if (allowFocused) return { el: focusedIn(document), point: null };
        throw fail('invalid_argument', 'Pass ref, or x and y.');
    }

    function isDisabled(el) {
        return !!el.disabled || el.getAttribute('aria-disabled') === 'true';
    }

    function fire(el, type, Constructor, init) {
        return el.dispatchEvent(new Constructor(type, init));
    }

    function focusTarget(el) {
        for (var current = el; current && current.nodeType === 1; current = current.parentElement) {
            if (current.tabIndex >= 0 || current.isContentEditable) return current;
        }
        return null;
    }

    // Where a pointer action lands: the element, scrolled into view, the point in it, and what covers that point.
    function pointerTarget(a) {
        var target = targetOf(a, false);
        var el = target.el;
        var doc = el.ownerDocument;
        var view = viewOf(el);
        var point = target.point;
        if (!point) {
            if (!inViewportRect(el)) el.scrollIntoView({ block: 'center', inline: 'center' });
            var rect = el.getBoundingClientRect();
            point = {
                x: Math.min(Math.max(rect.left + rect.width / 2, 0), Math.max(view.innerWidth - 1, 0)),
                y: Math.min(Math.max(rect.top + rect.height / 2, 0), Math.max(view.innerHeight - 1, 0))
            };
        }
        var top = deepElementFromPoint(doc, point.x, point.y);
        return {
            el: el, doc: doc, view: view, point: point,
            obscuredBy: top && top !== el && !el.contains(top) && !top.contains(el) ? describe(top).line : null
        };
    }

    // The keys held during an action, as the events of it tell them.
    function modifiersOf(names) {
        var modifiers = { ctrlKey: false, shiftKey: false, altKey: false, metaKey: false };
        names.forEach(function (modifier) {
            switch (String(modifier).trim().toLowerCase()) {
                case 'control': case 'ctrl': modifiers.ctrlKey = true; break;
                case 'shift': modifiers.shiftKey = true; break;
                case 'alt': case 'option': modifiers.altKey = true; break;
                case 'meta': case 'cmd': case 'command': case 'win': modifiers.metaKey = true; break;
                // The key that adds to a selection.
                case 'controlormeta': modifiers[/Mac/.test(navigator.platform) ? 'metaKey' : 'ctrlKey'] = true; break;
                case '': break;
                default: throw fail('invalid_argument', 'Unknown modifier "' + modifier + '". Use Control, Shift, Alt, Meta or ControlOrMeta.');
            }
        });
        return modifiers;
    }

    function pointerInit(target, button, buttons, detail, bubbles) {
        var keys = target.keys || {};
        return {
            bubbles: bubbles !== false, cancelable: bubbles !== false, composed: true, view: target.view, detail: detail,
            clientX: target.point.x, clientY: target.point.y, screenX: target.point.x, screenY: target.point.y,
            button: button, buttons: buttons, pointerId: 1, pointerType: 'mouse', isPrimary: true,
            ctrlKey: !!keys.ctrlKey, shiftKey: !!keys.shiftKey, altKey: !!keys.altKey, metaKey: !!keys.metaKey
        };
    }

    function ancestorsOf(el) {
        var chain = [];
        for (var current = el; current && current.nodeType === 1; current = current.parentElement) chain.unshift(current);
        return chain;
    }

    // Moves the pointer onto the target as a mouse would: out of what it was over, then over and into the target.
    // The enter and leave events do not bubble, so each element the pointer crosses gets its own.
    function movePointer(target) {
        var el = target.el;
        var Pointer = target.view.PointerEvent || target.view.MouseEvent;
        var Mouse = target.view.MouseEvent;
        var previous = state.hovered && state.hovered.deref();
        if (previous === el) {
            // Already there: a second entry would toggle what the first one opened.
            fire(el, 'pointermove', Pointer, pointerInit(target, 0, 0, 0));
            fire(el, 'mousemove', Mouse, pointerInit(target, 0, 0, 0));
            return;
        }
        var entered = ancestorsOf(el);
        if (previous && previous.isConnected && previous.ownerDocument === target.doc) {
            fire(previous, 'pointerout', Pointer, pointerInit(target, 0, 0, 0));
            fire(previous, 'mouseout', Mouse, pointerInit(target, 0, 0, 0));
            ancestorsOf(previous).reverse().forEach(function (left) {
                if (left.contains(el)) return;
                fire(left, 'pointerleave', Pointer, pointerInit(target, 0, 0, 0, false));
                fire(left, 'mouseleave', Mouse, pointerInit(target, 0, 0, 0, false));
            });
            entered = entered.filter(function (candidate) { return !candidate.contains(previous); });
        }
        fire(el, 'pointerover', Pointer, pointerInit(target, 0, 0, 0));
        entered.forEach(function (candidate) { fire(candidate, 'pointerenter', Pointer, pointerInit(target, 0, 0, 0, false)); });
        fire(el, 'mouseover', Mouse, pointerInit(target, 0, 0, 0));
        entered.forEach(function (candidate) { fire(candidate, 'mouseenter', Mouse, pointerInit(target, 0, 0, 0, false)); });
        fire(el, 'pointermove', Pointer, pointerInit(target, 0, 0, 0));
        fire(el, 'mousemove', Mouse, pointerInit(target, 0, 0, 0));
        state.hovered = typeof WeakRef === 'function' ? new WeakRef(el) : { deref: function () { return el; } };
    }

    function hover(a) {
        agentActs();
        var target = pointerTarget(a);
        movePointer(target);
        return takeDialogs({
            page: pageInfo(), element: target.el.isConnected ? describe(target.el).line : null, obscuredBy: target.obscuredBy
        });
    }

    function click(a) {
        var keys = modifiersOf(a.modifiers || []);
        agentActs(a.sameAction);
        var target = pointerTarget(a);
        target.keys = keys;
        var el = target.el;
        if (isDisabled(el)) throw fail('element_disabled', 'The element is disabled.');
        if (el.tagName === 'INPUT' && inputType(el) === 'file')
            throw fail('unsupported_element', 'Use browser_upload_file for a file field. A click would open a system dialog.');
        var doc = target.doc;
        var view = target.view;
        var obscuredBy = target.obscuredBy;
        var right = a.button === 'right';
        var Pointer = view.PointerEvent || view.MouseEvent;
        function init(buttons, detail) {
            return pointerInit(target, right ? 2 : 0, buttons, detail);
        }
        movePointer(target);
        var clicks = a.doubleClick && !right ? 2 : 1;
        for (var n = 1; n <= clicks; n++) {
            var pressed = right ? 2 : 1;
            fire(el, 'pointerdown', Pointer, init(pressed, n));
            if (fire(el, 'mousedown', view.MouseEvent, init(pressed, n))) {
                // A press moves the focus, or takes it away from a field the press is outside of.
                var focusable = focusTarget(el);
                var active = doc.activeElement;
                if (focusable) {
                    if (active !== focusable) focusable.focus({ preventScroll: true });
                } else if (active && active !== doc.body && active.blur) {
                    active.blur();
                }
            }
            fire(el, 'pointerup', Pointer, init(0, n));
            fire(el, 'mouseup', view.MouseEvent, init(0, n));
            if (right) fire(el, 'contextmenu', view.MouseEvent, init(0, n));
            else if (el.isConnected) fire(el, 'click', view.MouseEvent, init(0, n));
        }
        if (clicks === 2 && el.isConnected) fire(el, 'dblclick', view.MouseEvent, init(0, 2));
        return takeDialogs({ page: pageInfo(), element: el.isConnected ? describe(el).line : null, obscuredBy: obscuredBy });
    }

    // The address of the file an element stands for, or none for an element that has to be clicked to learn it.
    function downloadTarget(a) {
        if (!a.ref) return { page: pageInfo(), referrer: referrerOf(document, null) };
        var el = resolve(a.ref);
        // The address is the caller's, and the element says only where it was found.
        if (a.pageOnly) return { page: pageInfo(), referrer: referrerOf(el.ownerDocument, null) };
        var link = el.closest('a[href], area[href]');
        if (link) {
            var url = new URL(link.href, link.baseURI);
            var page = new URL(link.ownerDocument.URL);
            var here = url.origin === page.origin && url.pathname === page.pathname && url.search === page.search;
            var media = /\.(mp4|webm|mov|mkv|avi|mpeg|mp3|m4a|wav|flac|ogg|opus|aac|jpg|jpeg|png|gif|webp|bmp|svg)$/i.test(url.pathname);
            if (/^https?:$/.test(url.protocol) && !here && (link.hasAttribute('download') || media)) {
                return { page: pageInfo(), url: url.href, name: link.getAttribute('download') || null, referrer: referrerOf(link.ownerDocument, link) };
            }
        }
        if (/^(IMG|VIDEO|AUDIO)$/.test(el.tagName)) {
            var source = el.currentSrc || el.src;
            if (/^https?:/i.test(source)) return { page: pageInfo(), url: source, name: null, referrer: referrerOf(el.ownerDocument, el) };
            throw fail('unsupported_element', source
                ? 'The page made this ' + el.tagName.toLowerCase() + ' itself, so it has no address to save. Look for a download button.'
                : 'This ' + el.tagName.toLowerCase() + ' has no file yet. It may load once it is played or scrolled to.');
        }
        return { url: null };
    }

    // The file field an element stands for: itself, the one its label is for, or one inside it.
    function fileFieldOf(el) {
        var field = el.tagName === 'LABEL' && el.control ? el.control : el;
        if (field.tagName !== 'INPUT' || inputType(field) !== 'file') field = el.querySelector('input[type=file]');
        return field;
    }

    function uploadTarget(a) {
        var el = resolve(a.ref);
        if (isOtherSiteFrame(el)) throw fail('unsupported_element', 'This is a frame of another site. Read it with browser_read_page and its ref, and use a ref from there.');
        var field = fileFieldOf(el);
        if (field && isDisabled(field)) throw fail('element_disabled', 'The file field is disabled.');
        if (field && !field.multiple && a.count > 1) throw fail('invalid_argument', 'The file field takes one file.');
        return { page: pageInfo(), element: describe(field || el).line };
    }

    // The files come in parts, since one script cannot carry a large file.
    function uploadPart(a) {
        // Another document has no such element, and is told nothing.
        resolve(a.ref);
        if (a.first) state.upload = { run: a.run, files: a.files.map(function (file) { return { name: file.name, type: file.type, parts: [] }; }) };
        if (!state.upload || state.upload.run !== a.run) throw fail('page_changed', 'The page was replaced while the files were sent.');
        // Once the user has stopped the agent, nothing more arrives, not even word that it is over.
        var upload = state.upload;
        clearTimeout(upload.timer);
        upload.timer = setTimeout(function () { if (state.upload === upload) state.upload = null; }, 30000);
        if (a.data) {
            var text = atob(a.data);
            var bytes = new Uint8Array(text.length);
            for (var i = 0; i < text.length; i++) bytes[i] = text.charCodeAt(i);
            state.upload.files[a.index].parts.push(bytes);
        }
        return {};
    }

    // Puts the files into the field as a choice by the user would, or drops them on an element that takes a drop.
    function uploadEnd(a) {
        var upload = state.upload;
        state.upload = null;
        if (!upload || upload.run !== a.run) throw fail('page_changed', 'The page was replaced while the files were sent.');
        clearTimeout(upload.timer);
        var el = resolve(a.ref);
        agentActs();
        var view = viewOf(el);
        var transfer = new view.DataTransfer();
        upload.files.forEach(function (file) { transfer.items.add(new view.File(file.parts, file.name, { type: file.type })); });
        var field = fileFieldOf(el);
        if (field) {
            // The page can have closed it while the user was asked.
            if (isDisabled(field)) throw fail('element_disabled', 'The file field is disabled.');
            field.files = transfer.files;
            if (field.files.length !== upload.files.length) throw fail('unsupported_element', 'The file field did not take the files.');
            field.dispatchEvent(new view.Event('input', { bubbles: true, composed: true }));
            field.dispatchEvent(new view.Event('change', { bubbles: true }));
        } else {
            var rect = el.getBoundingClientRect();
            // An element says that it takes a drop by cancelling dragover, and gets none otherwise.
            var taken = false;
            ['dragenter', 'dragover', 'drop'].forEach(function (type) {
                if (type === 'drop' && !taken) return;
                var event = new view.DragEvent(type, {
                    bubbles: true, cancelable: true, composed: true, view: view, dataTransfer: transfer,
                    clientX: rect.left + rect.width / 2, clientY: rect.top + rect.height / 2
                });
                // Some engines leave out what a script gives the event.
                if (event.dataTransfer !== transfer) Object.defineProperty(event, 'dataTransfer', { value: transfer });
                if (!el.dispatchEvent(event) && type === 'dragover') taken = true;
            });
            if (!taken) {
                throw fail('unsupported_element', 'The element takes no files. Give the ref of a file field, which browser_find lists'
                    + ' with the selector input[type=file] even when it is hidden, or of an area to drop files on.');
            }
        }
        return takeDialogs({ page: pageInfo(), element: el.isConnected ? describe(field || el).line : null });
    }

    // What the element, or else the document, lets a file's server learn of the page, by the rules of the tab's own
    // download links.
    function referrerOf(doc, el) {
        var view = doc.defaultView || window;
        if (el && el.relList && el.relList.contains('noreferrer')) return 'no-referrer';
        var policy = el && el.referrerPolicy;
        if (!policy && typeof view.__beutlReferrerPolicy === 'function') {
            policy = view.__beutlReferrerPolicy();
        } else if (!policy) {
            Array.prototype.forEach.call(doc.querySelectorAll('meta[name=referrer i]'), function (meta) {
                var value = meta.content.trim().toLowerCase();
                if (/^(no-referrer|no-referrer-when-downgrade|origin|origin-when-cross-origin|same-origin|strict-origin|strict-origin-when-cross-origin|unsafe-url)$/.test(value)) policy = value;
            });
        }
        if (!policy && typeof view.__beutlDocumentReferrerPolicy === 'string') policy = view.__beutlDocumentReferrerPolicy;
        return policy === 'no-referrer' || policy === 'same-origin' ? policy : policy ? 'origin' : 'document';
    }

    function intersect(a, b) {
        return {
            left: Math.max(a.left, b.left), top: Math.max(a.top, b.top),
            right: Math.min(a.right, b.right), bottom: Math.min(a.bottom, b.bottom)
        };
    }

    // What an element shows its content in: the box inside its borders, in the viewport of its own document.
    function innerBox(el) {
        var rect = el.getBoundingClientRect();
        // Drawings have no borders, and no layout sizes to compare with.
        if (el.offsetWidth === undefined) return rect;
        // A transform scales the rectangle, but not the sizes of the layout.
        var scaleX = rect.width / el.offsetWidth || 1;
        var scaleY = rect.height / el.offsetHeight || 1;
        var left = rect.left + el.clientLeft * scaleX;
        var top = rect.top + el.clientTop * scaleY;
        return {
            left: left, top: top, right: left + el.clientWidth * scaleX, bottom: top + el.clientHeight * scaleY,
            scaleX: scaleX, scaleY: scaleY
        };
    }

    // The part of an element that the areas around it leave visible, in the viewport of its own document.
    function unclippedBox(el) {
        var box = el.getBoundingClientRect();
        var doc = el.ownerDocument;
        var position = styleOf(el).position;
        for (var current = el; position !== 'fixed';) {
            current = current.assignedSlot || current.parentElement || (current.getRootNode && current.getRootNode().host);
            // What the document itself cuts off is the viewport's part.
            if (!current || current === doc.body || current === doc.documentElement) break;
            var style = styleOf(current);
            // An element placed by an ancestor further out is not in the areas between.
            if (position === 'absolute' && style.position === 'static') continue;
            position = style.position;
            if (style.display === 'contents' || style.display === 'inline') continue;
            // overflow: clip can cut one direction and leave the other open.
            var inner = innerBox(current);
            var cutsX = style.overflowX !== 'visible';
            var cutsY = style.overflowY !== 'visible';
            box = intersect(box, {
                left: cutsX ? inner.left : -Infinity, right: cutsX ? inner.right : Infinity,
                top: cutsY ? inner.top : -Infinity, bottom: cutsY ? inner.bottom : Infinity
            });
        }
        return box;
    }

    // Where an element is visible in the viewport of the page, which is not its own when it is in a frame.
    function viewportRect(el) {
        var box = unclippedBox(el);
        for (var view = viewOf(el); view !== window; view = view.parent) {
            var frame = view.frameElement;
            var inner = innerBox(frame);
            var style = styleOf(frame);
            var x = inner.left + (parseFloat(style.paddingLeft) || 0) * inner.scaleX;
            var y = inner.top + (parseFloat(style.paddingTop) || 0) * inner.scaleY;
            box = intersect({
                left: x + box.left * inner.scaleX, top: y + box.top * inner.scaleY,
                right: x + box.right * inner.scaleX, bottom: y + box.bottom * inner.scaleY
            }, intersect(inner, unclippedBox(frame)));
        }
        return box;
    }

    // What a screenshot shows: the viewport, or the part of an element that fits into it.
    function captureTarget(a) {
        var width = window.innerWidth;
        var height = window.innerHeight;
        if (!(width > 0 && height > 0)) throw fail('unsupported_element', 'The page has no size in the tab.');
        if (!a.ref) return { page: pageInfo(), rect: { x: 0, y: 0, width: width, height: height } };
        var el = resolve(a.ref);
        var box = viewportRect(el);
        var inView = box.left >= 0 && box.top >= 0 && box.right <= width && box.bottom <= height;
        // Even an element in view can be scrolled out of an area around it.
        el.scrollIntoView({
            block: inView ? 'nearest' : el.getBoundingClientRect().height > height ? 'start' : 'center',
            inline: 'nearest', behavior: 'instant'
        });
        box = viewportRect(el);
        var left = Math.max(0, Math.floor(box.left));
        var top = Math.max(0, Math.floor(box.top));
        var right = Math.min(width, Math.ceil(box.right));
        var bottom = Math.min(height, Math.ceil(box.bottom));
        if (right <= left || bottom <= top) throw fail('unsupported_element', 'The element is not visible on the page.');
        return {
            page: pageInfo(), element: describe(el).line,
            rect: { x: left, y: top, width: right - left, height: bottom - top }
        };
    }

    var REQUEST_TYPES = [
        ['media', /\.(mp4|m4v|webm|mov|mkv|avi|mpe?g|ogv|mp3|m4a|wav|flac|ogg|oga|opus|aac|m3u8|mpd|m4s|weba)$/i],
        ['image', /\.(jpe?g|png|gif|webp|avif|bmp|svg|ico)$/i],
        ['font', /\.(woff2?|ttf|otf)$/i],
        ['style', /\.css$/i],
        ['script', /\.m?js$/i]
    ];
    var INITIATOR_TYPES = {
        video: 'media', audio: 'media', img: 'image', image: 'image', input: 'image', script: 'script', fetch: 'data',
        xmlhttprequest: 'data', beacon: 'data', iframe: 'page', frame: 'page', css: 'style'
    };

    // What a request was for. Its content type says so where the engine and the server let the page know it.
    function requestType(url, initiator, contentType) {
        if (/^(video|audio)\/|mpegurl|dash\+xml/i.test(contentType)) return 'media';
        if (/^image\//i.test(contentType)) return 'image';
        if (/^font\/|font-woff/i.test(contentType)) return 'font';
        if (/^text\/css/i.test(contentType)) return 'style';
        var path = '';
        try { path = new URL(url).pathname; } catch (e) { /* an address the engine wrote in a way of its own */ }
        for (var i = 0; i < REQUEST_TYPES.length; i++) {
            if (REQUEST_TYPES[i][1].test(path)) return REQUEST_TYPES[i][0];
        }
        return INITIATOR_TYPES[initiator] || 'other';
    }

    // The documents the tools reach, which are the page and its frames of the same site, each with its media elements.
    // A player is often a component with a shadow root of its own.
    function documentsOf(doc, found) {
        var item = { doc: doc, media: [] };
        found.push(item);
        (function walk(root) {
            var all = root.querySelectorAll('*');
            for (var i = 0; i < all.length && i < MAX_NODES; i++) {
                var el = all[i];
                if (el.tagName === 'VIDEO' || el.tagName === 'AUDIO') item.media.push(el);
                if (el.shadowRoot) walk(el.shadowRoot);
                if (el.tagName !== 'IFRAME' && el.tagName !== 'FRAME') continue;
                try {
                    if (el.contentDocument) documentsOf(el.contentDocument, found);
                } catch (e) { /* a frame of another site */ }
            }
        })(doc);
        return found;
    }

    // The files the page has requested, newest first, each address once. The timeline a page keeps for itself leaves out
    // what some engines load for a media element, so the addresses of those are added.
    function requests(a) {
        var query = a.query ? String(a.query).toLowerCase() : '';
        var now = Date.now();
        var byUrl = new Map();
        function add(url, initiator, contentType, time) {
            if (!/^https?:/i.test(url)) return null;
            var known = byUrl.get(url);
            if (!known) {
                known = { url: url, type: requestType(url, initiator, contentType), status: null, bytes: null, count: 0, time: time, element: null };
                byUrl.set(url, known);
            }
            known.time = Math.max(known.time, time);
            return known;
        }
        documentsOf(document, []).forEach(function (found) {
            var clock = (found.doc.defaultView || window).performance;
            // Only the page itself has more room from the start. From now on its frames do as well.
            clock.setResourceTimingBufferSize(2000);
            clock.getEntriesByType('resource').forEach(function (entry) {
                var item = add(entry.name, entry.initiatorType, entry.contentType || '', clock.timeOrigin + entry.startTime);
                if (!item) return;
                item.count++;
                if (entry.responseStatus) item.status = entry.responseStatus;
                // A part of a file tells less than the whole of it, and an answer without a body nothing: what was
                // transferred is then its headers, as for a file that the cache still had.
                if (entry.encodedBodySize) item.bytes = Math.max(item.bytes || 0, entry.encodedBodySize);
            });
            found.media.forEach(function (el) {
                var item = add(el.currentSrc || el.src, el.tagName.toLowerCase(), '', clock.timeOrigin);
                if (!item) return;
                item.type = 'media';
                item.element = describe(el).line;
            });
        });
        var found = Array.from(byUrl.values()).filter(function (item) {
            return (!a.type || item.type === a.type) && (!query || item.url.toLowerCase().indexOf(query) >= 0);
        });
        // The sort keeps the order of equals, so of two requests made together the later one comes first as well.
        found.reverse().sort(function (x, y) { return y.time - x.time; });
        var shown = [];
        var length = 0;
        for (var i = 0; i < found.length && shown.length < (a.limit | 0); i++) {
            // An address is of no use cut short, and one can be very long.
            length += found[i].url.length;
            if (shown.length && length > (a.maxChars | 0)) break;
            found[i].secondsAgo = Math.max(0, Math.round((now - found[i].time) / 100) / 10);
            delete found[i].time;
            shown.push(found[i]);
        }
        return { page: pageInfo(), requests: shown, total: found.length };
    }

    function setNativeValue(el, value) {
        var view = viewOf(el);
        var prototype = el.tagName === 'TEXTAREA' ? view.HTMLTextAreaElement.prototype : view.HTMLInputElement.prototype;
        var descriptor = Object.getOwnPropertyDescriptor(prototype, 'value');
        if (descriptor && descriptor.set) descriptor.set.call(el, value);
        else el.value = value;
        el.dispatchEvent(new view.Event('input', { bubbles: true }));
        el.dispatchEvent(new view.Event('change', { bubbles: true }));
    }

    function editableRoot(el) {
        if (!el.isContentEditable) return null;
        var root = el;
        while (root.parentElement && root.parentElement.isContentEditable) root = root.parentElement;
        return root;
    }

    function optionOf(el, name) {
        var wanted = collapse(name).toLowerCase();
        for (var i = 0; i < el.options.length; i++) {
            var option = el.options[i];
            if (collapse(option.label || option.text).toLowerCase() !== wanted && String(option.value).toLowerCase() !== wanted) continue;
            if (option.disabled) throw fail('element_disabled', 'The option ' + JSON.stringify(clip(name, NAME_LIMIT)) + ' is disabled.');
            return option;
        }
        throw fail('no_option', 'The list has no option with the label or value ' + JSON.stringify(clip(name, NAME_LIMIT)) + '.');
    }

    // Chooses these options of a list and no others.
    function chooseOptions(el, names) {
        if (!el.multiple && names.length !== 1) throw fail('invalid_argument', 'The list takes one option.');
        var chosen = names.map(function (name) { return optionOf(el, name); });
        var view = viewOf(el);
        el.focus({ preventScroll: true });
        if (el.multiple) {
            for (var i = 0; i < el.options.length; i++) el.options[i].selected = chosen.indexOf(el.options[i]) >= 0;
        } else {
            el.selectedIndex = chosen[0].index;
        }
        el.dispatchEvent(new view.Event('input', { bubbles: true }));
        el.dispatchEvent(new view.Event('change', { bubbles: true }));
        return { page: pageInfo(), element: describe(el).line, value: el.multiple ? Array.prototype.map.call(el.selectedOptions, function (option) { return option.value; }).join(', ') : el.value };
    }

    // Turns a checkbox, a radio button or a switch on or off with a click, as the user does.
    function setChecked(a) {
        var el = resolve(a.ref);
        if (el.tagName === 'LABEL' && el.control) el = el.control;
        var role = roleOf(el) || '';
        if (!/^(checkbox|radio|switch|menuitemcheckbox|menuitemradio)$/.test(role))
            throw fail('unsupported_element', 'The element is no checkbox, radio button or switch.');
        var native = el.tagName === 'INPUT';
        function isChecked() { return native ? el.checked : el.getAttribute('aria-checked') === 'true'; }
        var dialogs;
        agentActs(a.sameAction);
        if (isDisabled(el)) throw fail('element_disabled', 'The element is disabled.');
        if (isChecked() !== a.checked) {
            if (!a.checked && /radio/.test(role)) throw fail('invalid_argument', 'A radio button is turned off by turning another one on.');
            dialogs = click({ ref: refOf(el), button: 'left', sameAction: true }).dialogs;
            if (native && isChecked() !== a.checked) throw fail('unsupported_element', 'The page did not take the change.');
        }
        // What is made of other elements can show its new state a moment later.
        return {
            page: pageInfo(), element: el.isConnected ? describe(el).line : null,
            value: isChecked() !== a.checked ? null : a.checked ? 'checked' : 'unchecked', dialogs: dialogs
        };
    }

    // A form is filled as one action, whichever of its fields fail or are in another frame. So an answer chosen for a dialog
    // is good for all of it.
    function beginAction() {
        agentActs();
        return {};
    }

    // One field of a form.
    function fill(a) {
        if (typeof a.checked === 'boolean') return setChecked(a);
        if (!a.options) return type({ ref: a.ref, text: a.text, clear: true, sameAction: a.sameAction });
        var el = resolve(a.ref);
        if (el.tagName !== 'SELECT')
            throw fail('unsupported_element', 'The element is no list (select). For one made of other elements, click it and then the option.');
        agentActs(a.sameAction);
        if (isDisabled(el)) throw fail('element_disabled', 'The element is disabled.');
        refuseSensitive(el);
        return chooseOptions(el, a.options);
    }

    function type(a) {
        agentActs(a.sameAction);
        var el = targetOf(a, true).el;
        var text = String(a.text == null ? '' : a.text);
        var doc = el.ownerDocument;
        var view = viewOf(el);
        var tag = el.tagName;
        if (isDisabled(el) || el.readOnly) throw fail('element_disabled', 'The element is disabled or read-only.');
        refuseSensitive(el);
        if (tag === 'SELECT') return chooseOptions(el, [text]);
        var editable = editableRoot(el);
        if (tag !== 'INPUT' && tag !== 'TEXTAREA' && !editable)
            throw fail('unsupported_element', 'The element is not a text field. Click a text field first, or pass its ref.');
        if (tag === 'INPUT') {
            var kind = inputType(el);
            if (kind === 'checkbox' || kind === 'radio' || BUTTON_INPUTS[kind])
                throw fail('unsupported_element', 'Use browser_click' + (BUTTON_INPUTS[kind] ? '' : ', or checked of browser_fill_form,') + ' on a ' + kind + ' input.');
            if (kind === 'file')
                throw fail('unsupported_element', 'Use browser_upload_file for a file field. A click would open a system dialog.');
            if (!TEXT_INPUTS[kind]) {
                // Dates, colors and ranges take a whole value, not typed characters.
                el.focus({ preventScroll: true });
                setNativeValue(el, text);
                return { page: pageInfo(), element: describe(el).line, value: el.value };
            }
        }
        if (!inViewportRect(el)) el.scrollIntoView({ block: 'center', inline: 'center' });
        el.focus({ preventScroll: true });
        // The text goes where the focus is, which the page can have moved on.
        refuseSensitive(focusedIn(doc));
        if (editable) {
            var selection = view.getSelection();
            var inside = selection.rangeCount && editable.contains(selection.anchorNode);
            if (a.clear || !inside) {
                var range = doc.createRange();
                range.selectNodeContents(editable);
                if (!a.clear) range.collapse(false);
                selection.removeAllRanges();
                selection.addRange(range);
            }
            if (a.clear && !text) doc.execCommand('delete', false);
            text.split('\n').forEach(function (line, index) {
                if (index > 0) doc.execCommand('insertLineBreak', false);
                if (line) doc.execCommand('insertText', false, line);
            });
            return { page: pageInfo(), element: describe(el).line, value: clip(collapse(editable.innerText), ATTRIBUTE_LIMIT) };
        }
        var before = el.value;
        var expected = a.clear ? text : before + text;
        if (a.clear) el.select();
        else {
            try { el.setSelectionRange(before.length, before.length); } catch (e) { /* number and email inputs have no selection API */ }
        }
        var inserted = false;
        try {
            inserted = text ? doc.execCommand('insertText', false, text) : (a.clear && before ? doc.execCommand('delete', false) : true);
        } catch (e) {
            inserted = false;
        }
        // A page or engine that refuses the edit command still gets the value, with the events frameworks listen for.
        if (!inserted || el.value !== expected) setNativeValue(el, expected);
        return { page: pageInfo(), element: describe(el).line, value: clip(el.value, ATTRIBUTE_LIMIT) };
    }

    var NAMED_KEYS = {
        Enter: [13, 'Enter'], Tab: [9, 'Tab'], Escape: [27, 'Escape'], Backspace: [8, 'Backspace'], Delete: [46, 'Delete'],
        ArrowUp: [38, 'ArrowUp'], ArrowDown: [40, 'ArrowDown'], ArrowLeft: [37, 'ArrowLeft'], ArrowRight: [39, 'ArrowRight'],
        PageUp: [33, 'PageUp'], PageDown: [34, 'PageDown'], Home: [36, 'Home'], End: [35, 'End'], ' ': [32, 'Space']
    };
    var KEY_ALIASES = { space: ' ', spacebar: ' ', esc: 'Escape', 'return': 'Enter', up: 'ArrowUp', down: 'ArrowDown', left: 'ArrowLeft', right: 'ArrowRight', del: 'Delete' };

    function keyInfo(name) {
        var alias = KEY_ALIASES[name.toLowerCase()];
        if (alias) name = alias;
        var named = Object.keys(NAMED_KEYS).filter(function (candidate) { return candidate.toLowerCase() === name.toLowerCase(); })[0];
        if (named) return { key: named, code: NAMED_KEYS[named][1], keyCode: NAMED_KEYS[named][0], printable: named === ' ' };
        var functionKey = /^f([1-9]|1[0-2])$/i.exec(name);
        if (functionKey) return { key: 'F' + functionKey[1], code: 'F' + functionKey[1], keyCode: 111 + Number(functionKey[1]), printable: false };
        if (Array.from(name).length !== 1) throw fail('invalid_argument', 'Unknown key "' + name + '". Use a name such as Enter, Tab, Escape, ArrowDown, or one character.');
        var upper = name.toUpperCase();
        var code = /^[A-Z]$/.test(upper) ? 'Key' + upper : /^[0-9]$/.test(name) ? 'Digit' + name : '';
        return { key: name, code: code, keyCode: upper.length === 1 ? upper.charCodeAt(0) : 0, printable: true };
    }

    function isTextEntry(el) {
        if (el.isContentEditable) return true;
        if (el.tagName === 'TEXTAREA') return true;
        return el.tagName === 'INPUT' && !!TEXT_INPUTS[inputType(el)];
    }

    function scrollContainer(el, horizontal) {
        var doc = el.ownerDocument;
        for (var current = el; current && current !== doc.body && current !== doc.documentElement; current = current.parentElement || (current.getRootNode && current.getRootNode().host)) {
            if (current.nodeType !== 1) continue;
            var style = styleOf(current);
            var overflow = horizontal ? style.overflowX : style.overflowY;
            var room = horizontal ? current.scrollWidth - current.clientWidth : current.scrollHeight - current.clientHeight;
            if (/(auto|scroll|overlay)/.test(overflow) && room > 1) return current;
        }
        return doc.scrollingElement || doc.documentElement;
    }

    function scrollBy(el, dx, dy) {
        var container = scrollContainer(el, dx !== 0 && dy === 0);
        var before = [container.scrollLeft, container.scrollTop];
        container.scrollLeft += dx;
        container.scrollTop += dy;
        return {
            container: container,
            moved: container.scrollLeft !== before[0] || container.scrollTop !== before[1]
        };
    }

    function tabbables(doc) {
        var all = doc.querySelectorAll('a[href],button,input,select,textarea,summary,[tabindex],[contenteditable]');
        var result = [];
        for (var i = 0; i < all.length; i++) {
            var el = all[i];
            // WebKit reports -1 for an editable region that has no tabindex of its own.
            if ((el.tabIndex < 0 && !el.isContentEditable) || isDisabled(el) || (el.tagName === 'INPUT' && inputType(el) === 'hidden')) continue;
            var rect = el.getBoundingClientRect();
            if (rect.width === 0 && rect.height === 0) continue;
            if (styleOf(el).visibility !== 'visible') continue;
            result.push(el);
        }
        return result;
    }

    function submitFormOf(el) {
        var form = el.form;
        if (!form) return false;
        var button = form.querySelector('button:not([type]),button[type=submit],input[type=submit],input[type=image]');
        if (button) {
            if (isDisabled(button)) return false;
            button.click();
        } else if (form.requestSubmit) {
            form.requestSubmit();
        } else {
            form.submit();
        }
        return true;
    }

    // Script events never run the browser's own key handling, so the common defaults are done here.
    function defaultKeyAction(el, info, modifiers) {
        var doc = el.ownerDocument;
        var view = viewOf(el);
        var command = modifiers.ctrlKey || modifiers.metaKey;
        var textEntry = isTextEntry(el);
        var role = roleOf(el);
        var key = info.key;
        if (command) {
            if (key.toLowerCase() === 'a') {
                if (el.select && textEntry && !el.isContentEditable) el.select();
                else doc.execCommand('selectAll', false);
                return 'selectAll';
            }
            return 'none';
        }
        if (modifiers.altKey) return 'none';
        if (key === 'Enter') {
            if (el.tagName === 'TEXTAREA') return doc.execCommand('insertText', false, '\n') ? 'insertText' : 'none';
            if (el.isContentEditable) return doc.execCommand('insertParagraph', false) ? 'insertText' : 'none';
            if (el.tagName === 'INPUT' && !BUTTON_INPUTS[inputType(el)] && inputType(el) !== 'checkbox' && inputType(el) !== 'radio')
                return submitFormOf(el) ? 'submit' : 'none';
            if (el.tagName === 'SELECT') return 'none';
            if (role && INTERACTIVE_ROLES[role] || el.tagName === 'A') {
                el.click();
                return 'click';
            }
            return 'none';
        }
        if (key === ' ') {
            if (textEntry) return doc.execCommand('insertText', false, ' ') ? 'insertText' : 'none';
            if (role === 'button' || role === 'checkbox' || role === 'radio' || role === 'switch' || role === 'tab') {
                el.click();
                return 'click';
            }
            return scrollBy(el, 0, (modifiers.shiftKey ? -1 : 1) * Math.round(view.innerHeight * 0.85)).moved ? 'scroll' : 'none';
        }
        if (key === 'Tab') {
            var order = tabbables(doc);
            if (!order.length) return 'none';
            var index = order.indexOf(doc.activeElement);
            var next = modifiers.shiftKey ? (index <= 0 ? order.length - 1 : index - 1) : (index + 1) % order.length;
            order[next].focus();
            return 'focus';
        }
        if (key === 'Backspace' || key === 'Delete') {
            if (!textEntry) return 'none';
            return doc.execCommand(key === 'Backspace' ? 'delete' : 'forwardDelete', false) ? 'delete' : 'none';
        }
        if (/^(Arrow|Page|Home|End)/.test(key)) {
            if (textEntry || el.tagName === 'SELECT') return 'none';
            var page = Math.round(view.innerHeight * 0.85);
            var moved;
            if (key === 'Home' || key === 'End') {
                var container = scrollContainer(el, false);
                var before = container.scrollTop;
                container.scrollTop = key === 'Home' ? 0 : container.scrollHeight;
                moved = container.scrollTop !== before;
            } else {
                moved = scrollBy(el,
                    key === 'ArrowLeft' ? -40 : key === 'ArrowRight' ? 40 : 0,
                    key === 'ArrowUp' ? -40 : key === 'ArrowDown' ? 40 : key === 'PageUp' ? -page : key === 'PageDown' ? page : 0).moved;
            }
            return moved ? 'scroll' : 'none';
        }
        if (info.printable && textEntry) {
            var character = modifiers.shiftKey && key.length === 1 ? key.toUpperCase() : key;
            return doc.execCommand('insertText', false, character) ? 'insertText' : 'none';
        }
        return 'none';
    }

    function pressKey(a) {
        var parts = String(a.key || '').split('+');
        // "+" itself, alone or after modifiers, is written as a trailing plus.
        var name = parts[parts.length - 1] === '' && parts.length > 1 ? '+' : parts[parts.length - 1];
        var modifierNames = (a.modifiers || []).concat(parts.slice(0, name === '+' ? Math.max(parts.length - 2, 0) : parts.length - 1));
        var modifiers = modifiersOf(modifierNames);
        var info = keyInfo(name);
        agentActs(a.sameAction);
        var el = targetOf(a, true).el;
        if (a.ref) {
            var focusable = focusTarget(el);
            if (focusable && el.ownerDocument.activeElement !== focusable) focusable.focus({ preventScroll: true });
        }
        var types = info.printable && !modifiers.ctrlKey && !modifiers.metaKey;
        if (types) refuseSensitive(el);
        var view = viewOf(el);
        var count = Math.min(Math.max(a.count | 0, 1), 50);
        var action = 'none';
        var prevented = false;
        function keyEvent(type) {
            var init = {
                bubbles: true, cancelable: true, composed: true, view: view, key: info.key, code: info.code,
                keyCode: info.keyCode, which: info.keyCode, ctrlKey: modifiers.ctrlKey, shiftKey: modifiers.shiftKey,
                altKey: modifiers.altKey, metaKey: modifiers.metaKey
            };
            var event = new view.KeyboardEvent(type, init);
            if (event.keyCode !== info.keyCode) {
                try {
                    Object.defineProperty(event, 'keyCode', { get: function () { return info.keyCode; } });
                    Object.defineProperty(event, 'which', { get: function () { return info.keyCode; } });
                } catch (e) { /* the event still carries key and code */ }
            }
            return event;
        }
        for (var n = 0; n < count; n++) {
            var target = el.isConnected ? el : (document.activeElement || document.body);
            var proceed = target.dispatchEvent(keyEvent('keydown'));
            if (proceed && types) proceed = target.dispatchEvent(keyEvent('keypress'));
            // The character goes where the focus is now, which the page's handlers can have moved on.
            if (proceed && types) refuseSensitive(focusedIn(target.ownerDocument));
            if (proceed) action = defaultKeyAction(target, info, modifiers);
            else prevented = true;
            var after = target.isConnected ? target : (document.activeElement || document.body);
            after.dispatchEvent(keyEvent('keyup'));
        }
        var focused = document.activeElement;
        return {
            page: pageInfo(),
            element: el.isConnected ? describe(el).line : null,
            focused: focused && focused !== document.body && focused !== el ? describe(focused).line : null,
            handledByPage: prevented,
            action: action
        };
    }

    function scroll(a) {
        // Without a target the scroll goes where a wheel over the middle of the page would.
        var hasTarget = !!a.ref || (typeof a.x === 'number' && typeof a.y === 'number');
        var el = hasTarget ? targetOf(a, false).el
            : (deepElementFromPoint(document, window.innerWidth / 2, window.innerHeight / 2) || document.scrollingElement || document.documentElement);
        var view = viewOf(el);
        var moved = false;
        var container;
        if (a.to) {
            container = scrollContainer(el, false);
            var before = container.scrollTop;
            container.scrollTop = a.to === 'top' ? 0 : container.scrollHeight;
            moved = container.scrollTop !== before;
        } else if (a.direction) {
            var horizontal = a.direction === 'left' || a.direction === 'right';
            var sign = a.direction === 'up' || a.direction === 'left' ? -1 : 1;
            var amount = a.amount > 0 ? a.amount : Math.round((horizontal ? view.innerWidth : view.innerHeight) * 0.8);
            var result = scrollBy(el, horizontal ? sign * amount : 0, horizontal ? 0 : sign * amount);
            container = result.container;
            moved = result.moved;
        } else if (a.ref) {
            var top = el.getBoundingClientRect().top;
            el.scrollIntoView({ block: 'center', inline: 'center' });
            moved = Math.abs(el.getBoundingClientRect().top - top) > 0.5;
            container = scrollContainer(el.parentElement || el, false);
        } else {
            throw fail('invalid_argument', 'Pass direction, to, or a ref to bring into view.');
        }
        return {
            page: pageInfo(),
            moved: moved,
            scrolled: container === (document.scrollingElement || document.documentElement) ? 'page' : describe(container).line,
            scrollLeft: Math.round(container.scrollLeft),
            scrollTop: Math.round(container.scrollTop),
            maxScrollLeft: Math.max(0, container.scrollWidth - container.clientWidth),
            maxScrollTop: Math.max(0, container.scrollHeight - container.clientHeight)
        };
    }

    function errorText(error) {
        if (error && typeof error === 'object' && 'message' in error) return String(error.name || 'Error') + ': ' + String(error.message);
        return String(error);
    }

    function serialize(value, limit) {
        var json;
        if (value === undefined) return { json: null, type: 'undefined', truncated: false };
        try {
            if (value && value.nodeType === 1) json = JSON.stringify({ element: describe(value).line });
            else if (value && typeof value.length === 'number' && typeof value !== 'string' && value.length > 0
                && Array.prototype.every.call(value, function (item) { return item && item.nodeType === 1; })) {
                json = JSON.stringify({
                    elements: Array.prototype.slice.call(value, 0, 50).map(function (item) { return describe(item).line; }),
                    total: value.length
                });
            } else json = JSON.stringify(value);
        } catch (e) {
            json = undefined;
        }
        if (json === undefined) json = JSON.stringify(String(value));
        return { json: json.length > limit ? json.slice(0, limit) : json, type: typeof value, truncated: json.length > limit };
    }

    // code is the caller's script as an async function. The page's content security policy can forbid eval, so the
    // script arrives as source of this call instead, and its promise is collected by evaluatePoll.
    function evaluate(a) {
        // The same script again, after its first answer was lost.
        if (state.evaluated && state.evaluated.run === a.run) return { pending: state.evaluated.id };
        if (a.again) forgetParseErrors(a.lines);
        agentActs();
        var limit = a.maxChars | 0;
        var id = 'p' + state.nextPending++;
        state.evaluated = { run: a.run, id: id };
        var slot = state.pending[id] = { done: false };
        code().then(function (resolved) {
            slot.done = true;
            slot.result = serialize(resolved, limit);
        }, function (rejected) {
            slot.done = true;
            slot.exception = errorText(rejected);
        });
        return { pending: id };
    }

    // Best effort: a page that forbids eval hides the reason its script did not parse.
    function syntaxError(a) {
        forgetParseErrors(a.lines);
        try {
            new Function(String(a.code));
            return { message: null };
        } catch (e) {
            return { message: e instanceof SyntaxError ? errorText(e) : null };
        }
    }

    function evaluatePoll(a) {
        // A script that is still running keeps its dialogs the agent's, until the user does something themselves.
        if (state.dialogs && state.lastUserInput < state.lastAction) state.lastAction = Date.now();
        var slot = state.pending[a.id];
        if (!slot) return { page: pageInfo(), exception: 'The page was replaced before the promise settled.' };
        if (!slot.done) {
            if (a.abandon) delete state.pending[a.id];
            return { pending: a.id };
        }
        delete state.pending[a.id];
        return takeDialogs(slot.exception !== undefined
            ? { page: pageInfo(), exception: slot.exception }
            : { page: pageInfo(), result: slot.result });
    }

    try {
        // The call was made for one site. A page that moved elsewhere since then is left alone.
        if (typeof host === 'string' && location.hostname !== host) {
            throw fail('page_changed', 'The tab now shows ' + (location.hostname || 'a blank page') + ', not ' + (host || 'a blank page') + '.');
        }
        // Of the frames of other sites, only the page's own console is read.
        if (!args.frameId) hookConsole();
        var elsewhere = redirect(op, args);
        if (elsewhere) return answerText({ frame: elsewhere });
        var result;
        switch (op) {
            case 'info': result = { page: pageInfo() }; break;
            case 'readPage': result = takeDialogs(readPage(args)); break;
            case 'find': result = find(args); break;
            case 'click': result = click(args); break;
            case 'downloadTarget': result = downloadTarget(args); break;
            case 'captureTarget': result = captureTarget(args); break;
            case 'requests': result = requests(args); break;
            case 'uploadTarget': result = uploadTarget(args); break;
            case 'uploadPart': result = uploadPart(args); break;
            case 'uploadEnd': result = uploadEnd(args); break;
            case 'forgetAnswer': result = forgetAnswer(); break;
            case 'hover': result = hover(args); break;
            case 'type': result = takeDialogs(type(args)); break;
            case 'beginAction': result = beginAction(); break;
            case 'fill': result = takeDialogs(fill(args)); break;
            case 'console': result = consoleMessages(args); break;
            case 'pressKey': result = takeDialogs(pressKey(args)); break;
            case 'handleDialog': result = handleDialog(args); break;
            case 'waitProbe': result = waitProbe(args); break;
            case 'scroll': result = scroll(args); break;
            case 'evaluate': result = evaluate(args); break;
            case 'evaluatePoll': result = evaluatePoll(args); break;
            case 'syntaxError': result = syntaxError(args); break;
            default: throw fail('invalid_argument', 'Unknown operation ' + op + '.');
        }
        return answerText(result);
    } catch (error) {
        // An action that failed opens nothing the agent chose an answer for. A form goes on with its next field.
        if (op !== 'fill') state.answer = null;
        return answerText({
            error: {
                code: error && error.beutlCode ? error.beutlCode : 'script_failed',
                message: error && error.message ? String(error.message) : String(error)
            }
        });
    }
})
