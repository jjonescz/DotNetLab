export function registerEventListeners(dotNetObj) {
    const modelContentListeners = new Map();
    const registerInputModel = (model) => {
        if (model.uri.scheme !== 'file' || !model.uri.path.startsWith('/in/')) {
            return;
        }

        const uri = decodeURI(model.uri.toString());
        modelContentListeners.set(model, model.onDidChangeContent((e) => {
            dotNetObj.invokeMethodAsync('OnDidChangeInputModelContentAsync', uri, e).catch(console.error);
        }));
    };
    const modelCreatedListener = monaco.editor.onDidCreateModel(registerInputModel);
    const modelDisposedListener = monaco.editor.onWillDisposeModel((model) => {
        modelContentListeners.get(model)?.dispose();
        modelContentListeners.delete(model);
    });
    monaco.editor.getModels().forEach(registerInputModel);

    const keyDownHandler = (/** @type {KeyboardEvent} */ e) => {
        const ctrl = (e.ctrlKey || e.metaKey);
        if (ctrl && e.key === 's') {
            e.preventDefault();
            dotNetObj.invokeMethodAsync('CompileAndRenderAsync');
        } else if (ctrl && e.key === ';') {
            e.preventDefault();

            // Instead of just copying the URL directly in JavaScript,
            // invoke the.NET method so the URL is updated to reflect the current state and
            // the UI displays "copied" checkmark afterwards.
            dotNetObj.invokeMethodAsync('CopyUrlToClipboardAsync');
        }
    };

    let lastClipboardText = null;
    let clipboardTimerId = null;
    let clipboardMonitoringStarted = false;

    const readClipboard = async () => {
        try {
            const text = await navigator.clipboard.readText();
            if (text !== lastClipboardText) {
                lastClipboardText = text;
                dotNetObj.invokeMethodAsync('OnClipboardTextChanged', text);
            }
        } catch (e) {
            console.error(e);
        }
    };

    const focusHandler = () => {
        if (clipboardTimerId === null) {
            clipboardTimerId = setInterval(readClipboard, 1000);
        }
        readClipboard();
    };

    const blurHandler = () => {
        if (clipboardTimerId !== null) {
            clearInterval(clipboardTimerId);
            clipboardTimerId = null;
        }
    };

    const startClipboardMonitoring = () => {
        if (clipboardMonitoringStarted) {
            return;
        }

        clipboardMonitoringStarted = true;
        window.addEventListener('focus', focusHandler);
        window.addEventListener('blur', blurHandler);
        if (document.hasFocus()) {
            clipboardTimerId = setInterval(readClipboard, 1000);
            readClipboard();
        }
    };

    document.addEventListener('keydown', keyDownHandler);

    // Monitor clipboard but only once we have been granted permissions
    // (to avoid obtrusive permission popups).
    if (navigator.permissions?.query) {
        navigator.permissions.query({ name: 'clipboard-read' }).then((status) => {
            if (status.state === 'granted') {
                startClipboardMonitoring();
            } else {
                status.onchange = () => {
                    if (status.state === 'granted') {
                        startClipboardMonitoring();
                    }
                };
            }
        });
    }

    return () => {
        modelCreatedListener.dispose();
        modelDisposedListener.dispose();
        for (const listener of modelContentListeners.values()) {
            listener.dispose();
        }
        modelContentListeners.clear();
        document.removeEventListener('keydown', keyDownHandler);
        if (clipboardMonitoringStarted) {
            window.removeEventListener('focus', focusHandler);
            window.removeEventListener('blur', blurHandler);
            if (clipboardTimerId !== null) {
                clearInterval(clipboardTimerId);
            }
        }
    };
}

export function saveMonacoEditorViewState(editorId) {
    const result = blazorMonaco.editor.getEditor(editorId)?.saveViewState();
    return { Inner: result ? DotNet.createJSObjectReference(result) : null };
}

export function restoreMonacoEditorViewState(editorId, state) {
    blazorMonaco.editor.getEditor(editorId)?.restoreViewState(state);
}

const mobileTextSelectionDisposables = new Map();

export function enableMobileTextSelection(editorId) {
    mobileTextSelectionDisposables.get(editorId)?.();
    mobileTextSelectionDisposables.delete(editorId);

    const root = document.getElementById(editorId);
    if (!root) {
        console.warn(`enableMobileTextSelection: could not find editor container #${editorId}`);
        return;
    }

    const getEditor = () => blazorMonaco.editor.getEditor(editorId);
    const longPressDelay = 500;
    const movementTolerance = 8;
    let gesture = null;

    const clearGesture = () => {
        if (gesture) {
            clearTimeout(gesture.timer);
        }
        gesture = null;
    };

    const getPositionAtTouch = (editor, touch) =>
        editor.getTargetAtClientPoint(touch.clientX, touch.clientY)?.position;

    const getTrackedTouch = (touches, identifier) =>
        Array.from(touches).find((touch) => touch.identifier === identifier);

    const stopEvent = (event) => {
        event.preventDefault();
        event.stopImmediatePropagation();
    };

    const startSelection = () => {
        if (!gesture) {
            return;
        }

        const editor = getEditor();
        const model = editor?.getModel();
        if (!editor || !model) {
            clearGesture();
            return;
        }

        gesture.active = true;
        gesture.word = model.getWordAtPosition(gesture.anchor);
        const word = gesture.word;
        editor.setSelection(word
            ? {
                startLineNumber: gesture.anchor.lineNumber,
                startColumn: word.startColumn,
                endLineNumber: gesture.anchor.lineNumber,
                endColumn: word.endColumn,
            }
            : {
                startLineNumber: gesture.anchor.lineNumber,
                startColumn: gesture.anchor.column,
                endLineNumber: gesture.anchor.lineNumber,
                endColumn: gesture.anchor.column,
            });
    };

    const onTouchStart = (/** @type {TouchEvent} */ event) => {
        clearGesture();

        const lines = root.querySelector('.view-lines');
        if (event.touches.length !== 1 ||
            !(event.target instanceof Node) ||
            !lines?.contains(event.target)) {
            return;
        }

        const editor = getEditor();
        if (!editor) {
            return;
        }

        const touch = event.touches[0];
        const anchor = getPositionAtTouch(editor, touch);
        if (!anchor) {
            return;
        }

        gesture = {
            active: false,
            anchor,
            identifier: touch.identifier,
            timer: 0,
            startX: touch.clientX,
            startY: touch.clientY,
            word: null,
        };
        gesture.timer = setTimeout(startSelection, longPressDelay);
    };

    const onTouchMove = (/** @type {TouchEvent} */ event) => {
        if (!gesture) {
            return;
        }

        const touch = getTrackedTouch(event.touches, gesture.identifier);
        if (!touch) {
            clearGesture();
            return;
        }

        if (!gesture.active) {
            const distance = Math.hypot(
                touch.clientX - gesture.startX,
                touch.clientY - gesture.startY);
            if (distance > movementTolerance) {
                clearGesture();
            }
            return;
        }

        stopEvent(event);

        const editor = getEditor();
        const model = editor?.getModel();
        if (!editor || !model) {
            return;
        }

        const end = getPositionAtTouch(editor, touch);
        if (!end) {
            return;
        }

        const word = gesture.word;
        const backwards = model.getOffsetAt(end) < model.getOffsetAt(gesture.anchor);
        const start = backwards
            ? end
            : { lineNumber: gesture.anchor.lineNumber, column: word?.startColumn ?? gesture.anchor.column };
        const finish = backwards
            ? { lineNumber: gesture.anchor.lineNumber, column: word?.endColumn ?? gesture.anchor.column }
            : end;

        editor.setSelection({
            startLineNumber: start.lineNumber,
            startColumn: start.column,
            endLineNumber: finish.lineNumber,
            endColumn: finish.column,
        });
    };

    const onTouchEnd = () => {
        clearGesture();
    };

    root.addEventListener('touchstart', onTouchStart, { capture: true, passive: false });
    root.addEventListener('touchmove', onTouchMove, { capture: true, passive: false });
    root.addEventListener('touchend', onTouchEnd, { capture: true, passive: false });
    root.addEventListener('touchcancel', clearGesture, { capture: true, passive: true });

    mobileTextSelectionDisposables.set(editorId, () => {
        clearGesture();
        root.removeEventListener('touchstart', onTouchStart, true);
        root.removeEventListener('touchmove', onTouchMove, true);
        root.removeEventListener('touchend', onTouchEnd, true);
        root.removeEventListener('touchcancel', clearGesture, true);
    });
}

/** @type {Map<string, MutationObserver[]>} */
const virtualKeyboardObservers = new Map();

export function setVirtualKeyboardDisabled(editorId, disabled) {
    virtualKeyboardObservers.get(editorId)?.forEach((o) => o.disconnect());
    virtualKeyboardObservers.delete(editorId);

    const root = document.getElementById(editorId);
    if (!root) {
        console.warn(`setVirtualKeyboardDisabled: could not find editor container #${editorId}`);
        return;
    }

    if (!disabled) {
        root.querySelector('.native-edit-context')?.removeAttribute('inputmode');
        return;
    }

    const observers = [];
    virtualKeyboardObservers.set(editorId, observers);

    let current = null;
    let currentAttrObserver = null;

    const ensureInputMode = (el) => {
        if (el.getAttribute('inputmode') !== 'none') {
            el.setAttribute('inputmode', 'none');
        }
    };

    const attach = () => {
        const el = root.querySelector('.native-edit-context');

        // Skip early if the element is missing or unchanged.
        if (!el || el === current) {
            return;
        }
        current = el;

        // Stop watching the previous (now replaced) element.
        if (currentAttrObserver) {
            currentAttrObserver.disconnect();
            observers.splice(observers.indexOf(currentAttrObserver), 1);
        }

        ensureInputMode(el);

        // Re-apply if Monaco clears `inputmode` on this element (cheap: one attribute).
        currentAttrObserver = new MutationObserver(() => ensureInputMode(el));
        currentAttrObserver.observe(el, { attributes: true, attributeFilter: ['inputmode'] });
        observers.push(currentAttrObserver);
    };

    // Watch only for the input element being (re)created.
    const rootObserver = new MutationObserver(attach);
    rootObserver.observe(root, { childList: true, subtree: true });
    observers.push(rootObserver);

    attach();
}

export function dispose() {
    for (const disposable of mobileTextSelectionDisposables.values()) {
        disposable();
    }
    mobileTextSelectionDisposables.clear();

    for (const observers of virtualKeyboardObservers.values()) {
        observers.forEach((o) => o.disconnect());
    }

    virtualKeyboardObservers.clear();
}

export function copyUrlToClipboard(urlPrefix) {
    navigator.clipboard.writeText(urlPrefix ? `${urlPrefix}${location.hash}` : location.href);
}

export function getClipboardText() {
    return navigator.clipboard.readText();
}
