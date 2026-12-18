import { initializeChecklist, TiptapHelper, registerIsShoppingModeActive, CheckableParagraphHelper, exportChecklistAsPlainText } from '../prose-mirror-bundle.js';

var _page;
var _savedColorSelection = null;

// Initializes the prosemirror editor
export function initialize(dotnetPage, editorContainer, shoppingModeActive) {
    _page = dotnetPage;
    _page.editor = initializeChecklist(editorContainer);
    _page.isBundlingNoteContentChanges = false;
    _page.shoppingModeActive = shoppingModeActive;
     registerIsShoppingModeActive(function () { return _page.shoppingModeActive; });

    _page.editor.on('selectionUpdate', onSelectionUpdate);
    _page.editor.on('update', onUpdate);
}

// Finalizes the prosemirror editor
export function finalize() {
    if (_page) {
        _page.editor.off('selectionUpdate', onSelectionUpdate);
        _page.editor.off('update', onUpdate);
    }
    _page.editor = null;
    _page = null;
}

function IsInitialized() {
    return _page && _page.editor;
}

// By setting the content after loading the page, we can avoid that the content has to be
// declared pre rendered as javascript and therefore would occupy memory twice.
export function setNoteContent(text) {
    if (!IsInitialized()) return;

    try {
        _page.editor.chain().setMeta('addToHistory', false).setContent(text).run();
    }
    catch (ex) {
        _page.editor.setEditable(false);
    }
}

export function getAsPlainText() {
    return exportChecklistAsPlainText(_page.editor);
}

export function sessionSaveScrollTop(sessionId, editorContainer) {
    if (!IsInitialized()) return;
    TiptapHelper.sessionSaveScrollTop(sessionId, editorContainer);
}

export function sessionLoadScrollTop(sessionId, editorContainer) {
    if (!IsInitialized()) return;
    TiptapHelper.sessionLoadScrollTop(sessionId, editorContainer);
}
export function setEditable(editable) {
    if (!IsInitialized()) return;

    _page.editor.setEditable(editable);
}

export function setShoppingModeActive(shoppingModeActive) {
    if (!IsInitialized()) return;

    _page.shoppingModeActive = shoppingModeActive;
}

export function toggleFormatAndRefresh(formatName, formatParameter) {
    if (!IsInitialized()) return;

    TiptapHelper.toggleFormat(_page.editor, formatName, formatParameter);
    onActiveFormatStateChanged();
}

function onActiveFormatStateChanged() {
    if (!IsInitialized()) return;

    var states = [
        TiptapHelper.isFormatActive(_page.editor, 'heading', { level: 1 }),
        TiptapHelper.isFormatActive(_page.editor, 'heading', { level: 2 }),
        TiptapHelper.isFormatActive(_page.editor, 'heading', { level: 3 }),
        TiptapHelper.isFormatActive(_page.editor, 'bold'),
        TiptapHelper.isFormatActive(_page.editor, 'italic'),
        TiptapHelper.isFormatActive(_page.editor, 'underline'),
        TiptapHelper.isFormatActive(_page.editor, 'strike'),
        TiptapHelper.isFormatActive(_page.editor, 'codeblock'),
        TiptapHelper.isFormatActive(_page.editor, 'blockquote'),
        TiptapHelper.isFormatActive(_page.editor, 'bulletlist'),
        TiptapHelper.isFormatActive(_page.editor, 'orderedlist')
    ];
    _page.invokeMethodAsync('RefreshActiveFormatState', states);
}

function onSelectionUpdate(params) {
    onActiveFormatStateChanged();
}

function onUpdate(params) {
    onNoteContentChanged(params.editor);
}

function onNoteContentChanged(editor) {
    if (!IsInitialized()) return;

    if (!_page.isBundlingNoteContentChanges) {
        var noteContent = editor.getHTML();
        _page.invokeMethodAsync('SetNoteContent', noteContent);
    }
}

/* Collects all calls to onNoteContentChanged() and bundles them to a single call. */
function bundleNoteContentChanged(delegate) {
    if (!IsInitialized()) return;

    try {
        _page.isBundlingNoteContentChanges = true;
        delegate();
    }
    finally {
        _page.isBundlingNoteContentChanges = false;
    }
    onNoteContentChanged(_page.editor);
}

export function undo() {
    if (!IsInitialized()) return;

    _page.editor.commands.undo();
}

export function redo() {
    if (!IsInitialized()) return;

    _page.editor.commands.redo();
}

function collectTextMatches(doc, searchPattern) {
    var matches = [];
    if (!searchPattern) return matches;

    var needle = searchPattern.toLowerCase();
    var needleLen = needle.length;
    doc.descendants(function (node, pos) {
        if (!node.isText || !node.text) return;
        var haystack = node.text.toLowerCase();
        var startIndex = 0;
        while (startIndex <= haystack.length - needleLen) {
            var idx = haystack.indexOf(needle, startIndex);
            if (idx < 0) break;
            matches.push({ from: pos + idx, to: pos + idx + needleLen });
            startIndex = idx + needleLen;
        }
    });
    return matches;
}

export function search(searchPattern) {
    if (!IsInitialized()) return 0;

    TiptapHelper.searchAndHighlight(_page.editor, searchPattern);
    TiptapHelper.selectNextWhileTyping(_page.editor);
    return collectTextMatches(_page.editor.state.doc, searchPattern).length;
}

export function findNext() {
    if (!IsInitialized()) return;

    TiptapHelper.selectNext(_page.editor);
}

export function findPrevious() {
    if (!IsInitialized()) return;

    TiptapHelper.selectPrevious(_page.editor);
}

export function replaceCurrent(searchPattern, replacement) {
    if (!IsInitialized() || !searchPattern) return { replaced: false, remaining: 0 };

    var editor = _page.editor;
    var state = editor.state;
    var sel = state.selection;
    var rep = replacement == null ? '' : String(replacement);
    var target = null;

    if (!sel.empty) {
        var selectedText = state.doc.textBetween(sel.from, sel.to, '');
        if (selectedText.toLowerCase() === searchPattern.toLowerCase()) {
            target = { from: sel.from, to: sel.to };
        }
    }

    if (!target) {
        var matches = collectTextMatches(state.doc, searchPattern);
        if (matches.length === 0) return { replaced: false, remaining: 0 };
        for (var i = 0; i < matches.length; i++) {
            if (matches[i].from >= sel.from) {
                target = matches[i];
                break;
            }
        }
        if (!target) target = matches[0];
    }

    var tr = state.tr.insertText(rep, target.from, target.to);
    editor.view.dispatch(tr);
    TiptapHelper.searchAndHighlight(editor, searchPattern);
    var remaining = collectTextMatches(editor.state.doc, searchPattern).length;
    if (remaining > 0) {
        TiptapHelper.selectNext(editor);
    }
    return { replaced: true, remaining: remaining };
}

export function replaceAll(searchPattern, replacement) {
    if (!IsInitialized() || !searchPattern) return 0;

    var editor = _page.editor;
    var state = editor.state;
    var rep = replacement == null ? '' : String(replacement);
    var matches = collectTextMatches(state.doc, searchPattern);
    if (matches.length === 0) return 0;

    var tr = state.tr;
    for (var i = matches.length - 1; i >= 0; i--) {
        tr = tr.insertText(rep, matches[i].from, matches[i].to);
    }
    editor.view.dispatch(tr);
    TiptapHelper.searchAndHighlight(editor, searchPattern);
    return matches.length;
}

export function moveChecklistItem(upwards, singleStep) {
    if (!IsInitialized()) return;

    CheckableParagraphHelper.moveChecklist(_page.editor, upwards, singleStep);
}

export function sortPendingToTop() {
    if (!IsInitialized()) return;

    bundleNoteContentChanged(function () { CheckableParagraphHelper.sortPendingToTop(_page.editor); });
}

export function sortAlphabetical() {
    if (!IsInitialized()) return;

    bundleNoteContentChanged(function () { CheckableParagraphHelper.sortAlphabetical(_page.editor); });
}

export function setForAllToTodo() {
    if (!IsInitialized()) return;

    bundleNoteContentChanged(function () { CheckableParagraphHelper.setCheckStateForAllToTodo(_page.editor); });
}

export function setForAllToDone() {
    if (!IsInitialized()) return;

    bundleNoteContentChanged(function () { CheckableParagraphHelper.setCheckStateForAllToDone(_page.editor); });
}

export function setForAllToDisabled() {
    if (!IsInitialized()) return;

    bundleNoteContentChanged(function () { CheckableParagraphHelper.setCheckStateForAllToDisabled(_page.editor); });
}

export function rememberSelectionForColor() {
    if (!IsInitialized()) return;

    try {
        var sel = _page.editor.view.state.selection;
        _savedColorSelection = { from: sel.from, to: sel.to, empty: sel.empty };
    }
    catch (ex) {
        _savedColorSelection = null;
    }
}

function getLineOrSelectionRange(editor) {
    var state = editor.view.state;
    var sel = state.selection;
    if (_savedColorSelection &&
        _savedColorSelection.from >= 0 &&
        _savedColorSelection.to <= state.doc.content.size) {
        if (!_savedColorSelection.empty) {
            return { from: _savedColorSelection.from, to: _savedColorSelection.to, wasEmpty: false };
        }
        sel = state.doc.resolve(_savedColorSelection.from);
        var blockStart = sel.start(sel.depth);
        var blockEnd = sel.end(sel.depth);
        if (blockEnd > blockStart) {
            return { from: blockStart, to: blockEnd, wasEmpty: true, cursorPos: _savedColorSelection.from };
        }
        return { from: _savedColorSelection.from, to: _savedColorSelection.to, wasEmpty: true, cursorPos: _savedColorSelection.from };
    }

    if (!sel.empty) {
        return { from: sel.from, to: sel.to, wasEmpty: false };
    }
    var $from = sel.$from;
    var start = $from.start($from.depth);
    var end = $from.end($from.depth);
    if (end > start) {
        return { from: start, to: end, wasEmpty: true, cursorPos: sel.from };
    }
    return { from: sel.from, to: sel.to, wasEmpty: true, cursorPos: sel.from };
}

export function applyLineOrSelectionColor(colorHex, isBackground) {
    if (!IsInitialized() || !colorHex) return;

    var editor = _page.editor;
    var range = getLineOrSelectionRange(editor);
    var chain = editor.chain().focus();
    if (range.to > range.from) {
        chain = chain.setTextSelection({ from: range.from, to: range.to });
    }
    if (isBackground) {
        chain = chain.setBackgroundColor(colorHex);
    } else {
        chain = chain.setColor(colorHex);
    }
    if (range.wasEmpty && typeof range.cursorPos === 'number') {
        chain = chain.setTextSelection(range.cursorPos);
    }
    chain.run();
    _savedColorSelection = null;
    onNoteContentChanged(editor);
}

export function clearLineOrSelectionColor(isBackground) {
    if (!IsInitialized()) return;

    var editor = _page.editor;
    var range = getLineOrSelectionRange(editor);
    var chain = editor.chain().focus();
    if (range.to > range.from) {
        chain = chain.setTextSelection({ from: range.from, to: range.to });
    }
    chain = chain.unsetColor().unsetBackgroundColor();
    if (range.wasEmpty && typeof range.cursorPos === 'number') {
        chain = chain.setTextSelection(range.cursorPos);
    }
    chain.run();
    _savedColorSelection = null;
    onNoteContentChanged(editor);
}
