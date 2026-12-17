import { initializeEditor, TiptapHelper, exportAsPlainText } from '../prose-mirror-bundle.js';

var _page;
var _editorNoteId;
var _savedColorSelection = null;

// Initializes the prosemirror editor
export function initialize(dotnetPage, noteId, editorContainer, shoppingModeActive) {
    _page = dotnetPage;
    _editorNoteId = noteId;
    _page.editor = initializeEditor(editorContainer);

    _page.editor.on('selectionUpdate', onSelectionUpdate);
    _page.editor.on('update', onUpdate);

    document.addEventListener('custom-link-clicked', function (event) {
        var href = event && event.detail ? event.detail : null;
        _page.invokeMethodAsync('OpenLinkDialog', href);
    });
}

// Finalizes the prosemirror editor
export function finalize(noteId) {
    // The module is shared between note pages, so a page which is closed after a newer page
    // already took over the editor must not clear it.
    if (!_page || (noteId && (_editorNoteId !== noteId)))
        return;

    if (_page.editor) {
        _page.editor.off('selectionUpdate', onSelectionUpdate);
        _page.editor.off('update', onUpdate);
    }
    _page.editor = null;
    _page = null;
    _editorNoteId = null;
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
    return exportAsPlainText(_page.editor);
}

export function getHtml() {
    if (!IsInitialized()) return "";
    try {
        return _page.editor.getHTML() || "";
    }
    catch (ex) {
        return "";
    }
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

export function toggleFormatAndRefresh(formatName, formatParameter) {
    if (!IsInitialized()) return;

    TiptapHelper.toggleFormat(_page.editor, formatName, formatParameter);
    onActiveFormatStateChanged();
}

export function callInsertHorizontalRule() {
    if (!IsInitialized()) return;

    TiptapHelper.insertHorizontalRule(_page.editor);
}

export function insertTable() {
    if (!IsInitialized()) return;

    _page.editor.chain().focus().insertTable({ rows: 3, cols: 3, withHeaderRow: true }).run();
}

export function addTableRowAfter() {
    if (!IsInitialized()) return;

    _page.editor.chain().focus().addRowAfter().run();
}

export function deleteTableRow() {
    if (!IsInitialized()) return;

    _page.editor.chain().focus().deleteRow().run();
}

export function addTableColumnAfter() {
    if (!IsInitialized()) return;

    _page.editor.chain().focus().addColumnAfter().run();
}

export function deleteTableColumn() {
    if (!IsInitialized()) return;

    _page.editor.chain().focus().deleteColumn().run();
}

export function deleteTable() {
    if (!IsInitialized()) return;

    _page.editor.chain().focus().deleteTable().run();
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

const MAX_IMAGE_EDGE = 1600;

// Inserts a picture, which was picked by the user, at the current position. The picture is
// downscaled in the webview to keep the note (and therefore the synchronized repository) small.
// Returns "ok" when the picture was inserted, otherwise a diagnostic message.
export async function insertImageFromBase64(base64) {
    if (!IsInitialized()) return 'no-editor';
    if (!base64) return 'no-data';

    const originalDataUrl = 'data:' + detectImageMime(base64ToBytes(base64)) + ';base64,' + base64;
    try {
        const bytes = base64ToBytes(base64);
        const mime = detectImageMime(bytes);
        const blob = new Blob([bytes], { type: mime });
        const { image, url } = await loadImageElement(blob);
        try {
            TiptapHelper.insertImage(_page.editor, downscaleImage(image, mime));
        } finally {
            URL.revokeObjectURL(url);
        }
        return 'ok';
    }
    catch (ex) {
        // Never lose the picked picture, insert it unmodified as a fallback.
        try {
            TiptapHelper.insertImage(_page.editor, originalDataUrl);
            return 'ok-unscaled';
        }
        catch (ex2) {
            return 'failed: first=' + describeException(ex) + ' second=' + describeException(ex2);
        }
    }
}

function describeException(ex) {
    if (!ex) return 'null';
    if (ex.message) return ex.message;
    try { return String(ex); } catch (ignore) { return 'unknown'; }
}

function base64ToBytes(base64) {
    const binary = atob(base64);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++)
        bytes[i] = binary.charCodeAt(i);
    return bytes;
}

function detectImageMime(bytes) {
    if (bytes.length >= 8 && bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4E && bytes[3] === 0x47)
        return 'image/png';
    if (bytes.length >= 3 && bytes[0] === 0xFF && bytes[1] === 0xD8 && bytes[2] === 0xFF)
        return 'image/jpeg';
    if (bytes.length >= 6 && bytes[0] === 0x47 && bytes[1] === 0x49 && bytes[2] === 0x46)
        return 'image/gif';
    if (bytes.length >= 12 && bytes[8] === 0x57 && bytes[9] === 0x45 && bytes[10] === 0x42 && bytes[11] === 0x50)
        return 'image/webp';
    if (bytes.length >= 2 && bytes[0] === 0x42 && bytes[1] === 0x4D)
        return 'image/bmp';
    return 'image/png';
}

function loadImageElement(blob) {
    return new Promise((resolve, reject) => {
        const url = URL.createObjectURL(blob);
        const image = new Image();
        image.onload = () => resolve({ image: image, url: url });
        image.onerror = (error) => {
            URL.revokeObjectURL(url);
            reject(error);
        };
        image.src = url;
    });
}

function downscaleImage(image, mime) {
    let width = image.naturalWidth || image.width;
    let height = image.naturalHeight || image.height;
    const scale = Math.min(1, MAX_IMAGE_EDGE / Math.max(width, height));
    if (scale < 1) {
        width = Math.max(1, Math.round(width * scale));
        height = Math.max(1, Math.round(height * scale));
    }

    const canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    const context = canvas.getContext('2d');

    // Keep lossless formats (which can have transparency) as PNG, recompress pictures as JPEG.
    const keepPng = (mime === 'image/png' || mime === 'image/gif');
    if (!keepPng) {
        context.fillStyle = '#ffffff';
        context.fillRect(0, 0, width, height);
    }
    context.drawImage(image, 0, 0, width, height);

    return keepPng ? canvas.toDataURL('image/png') : canvas.toDataURL('image/jpeg', 0.85);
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

// Large notes (e.g. with an embedded picture) can exceed the maximum size of a single JS to .NET
// message, so the content is transferred in chunks.
const CONTENT_CHUNK_SIZE = 32 * 1024;

function onNoteContentChanged(editor) {
    if (!IsInitialized()) return;

    var noteContent = editor.getHTML();
    if (noteContent.length <= CONTENT_CHUNK_SIZE) {
        _page.invokeMethodAsync('SetNoteContent', noteContent);
        return;
    }

    var total = Math.ceil(noteContent.length / CONTENT_CHUNK_SIZE);
    for (var index = 0; index < total; index++) {
        var part = noteContent.substr(index * CONTENT_CHUNK_SIZE, CONTENT_CHUNK_SIZE);
        _page.invokeMethodAsync('SetNoteContentChunk', index, total, part);
    }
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

export function prepareLinkDialog() {
    if (!IsInitialized()) return;

    _page.editor.chain().focus().run();
    var selectedUrl = _page.editor.getAttributes('link').href;
    if (selectedUrl) {
        _page.editor.commands.extendMarkRange('link');
        var text = TiptapHelper.selectWordAtCurrentPosition(_page.editor);
        return [
            selectedUrl,
            text,
        ];
    }
    else {
        var text = TiptapHelper.selectWordAtCurrentPosition(_page.editor);
        return [
            '',
            text,
        ];
    }
}

export function linkDialogOkPressed(oldLinkUrl, newLinkUrl, oldLinkTitle, newLinkTitle) {
    if (!IsInitialized()) return;

    var newLinkIsEmpty = !newLinkUrl;
    var urlChanged = newLinkUrl != oldLinkUrl;
    var titleChanged = newLinkTitle != oldLinkTitle;
    if (!urlChanged && !titleChanged)
        return;

    var commandChain = _page.editor.chain().focus().extendMarkRange('link');

    if (newLinkIsEmpty) {
        commandChain = commandChain.unsetLink();
    }
    else if (titleChanged) {
        var selection = _page.editor.view.state.selection;
        commandChain = commandChain.command(({ tr }) => {
            tr.insertText(newLinkTitle);
            return true;
        });
        commandChain = commandChain.setTextSelection({ from: selection.$from.pos, to: selection.$from.pos + newLinkTitle.length });
        commandChain = commandChain.setLink({ href: newLinkUrl });
    }
    else if (urlChanged) {
        commandChain = commandChain.setLink({ href: newLinkUrl });
    }
    commandChain.run();
}

// Inserts a link at the current position. When text is selected, the selection becomes the link,
// otherwise a new link with the given title is inserted.
export function insertLinkAtSelection(url, title) {
    if (!IsInitialized() || !url) return;

    var editor = _page.editor;
    var selection = editor.view.state.selection;
    if (!selection.empty) {
        editor.chain().focus().setLink({ href: url }).run();
        return;
    }

    editor.chain().focus().insertContent({
        type: 'text',
        text: title || url,
        marks: [{ type: 'link', attrs: { href: url } }]
    }).run();
}

// Inserts plain text at the current position, e.g. the result of a barcode scan.
export function insertTextAtSelection(text) {
    if (!IsInitialized() || !text) return;

    _page.editor.chain().focus().insertContent({ type: 'text', text: text }).run();
}

// Returns the currently selected text, or an empty string.
export function getSelectedText() {
    if (!IsInitialized()) return '';

    var selection = _page.editor.state.selection;
    if (selection.empty) return '';
    return _page.editor.state.doc.textBetween(selection.from, selection.to, ' ');
}

// Replaces the current selection with the given text (or inserts it at the caret).
export function replaceSelectionWithText(text) {
    if (!IsInitialized() || !text) return;

    var editor = _page.editor;
    var selection = editor.state.selection;
    if (selection.empty)
        editor.chain().focus().insertContent(text).run();
    else
        editor.chain().focus().insertContentAt({ from: selection.from, to: selection.to }, text).run();
}
