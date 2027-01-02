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
    if (!getEditor()?.getDomNode()) {
        let retry = 0;
        let cancelled = false;
        const observer = new MutationObserver(() => installWhenReady());
        const installWhenReady = () => {
            if (cancelled || !getEditor()?.getDomNode()) {
                if (!cancelled) {
                    clearTimeout(retry);
                    retry = setTimeout(installWhenReady, 50);
                }
                return;
            }

            cancelled = true;
            clearTimeout(retry);
            observer.disconnect();
            enableMobileTextSelection(editorId);
        };
        observer.observe(root, { childList: true, subtree: true });
        mobileTextSelectionDisposables.set(editorId, () => {
            cancelled = true;
            clearTimeout(retry);
            observer.disconnect();
        });
        installWhenReady();
        return;
    }

    const longPressDelay = 500;
    const movementTolerance = 8;
    const edgeThreshold = 40;
    let gesture = null;
    let handlesEnabled = false;
    let selectionDrag = null;
    let selectionDragFrame = 0;

    const clearGesture = () => {
        if (gesture) {
            clearTimeout(gesture.timer);
        }
        gesture = null;
    };

    const stopSelectionDrag = () => {
        if (selectionDragFrame) {
            cancelAnimationFrame(selectionDragFrame);
            selectionDragFrame = 0;
        }
        selectionDrag = null;
    };

    const getTrackedTouch = (touches, identifier) =>
        Array.from(touches).find((touch) => touch.identifier === identifier);

    const getVisibleContextMenu = () => {
        for (const shadowHost of document.querySelectorAll('.shadow-root-host')) {
            const menu = shadowHost.shadowRoot
                ?.querySelector('.context-view.monaco-menu-container');
            if (menu && menu.getBoundingClientRect().width > 0) {
                return menu;
            }
        }
        return null;
    };

    const closeSelectionContextMenu = () => {
        const menu = getVisibleContextMenu();
        if (!menu) {
            return;
        }

        const shadowRoot = menu.getRootNode();
        const target = shadowRoot.activeElement ?? menu;
        const event = new KeyboardEvent('keydown', {
            key: 'Escape',
            code: 'Escape',
            bubbles: true,
            cancelable: true,
            composed: true,
        });
        Object.defineProperty(event, 'keyCode', { get: () => 27 });
        Object.defineProperty(event, 'which', { get: () => 27 });
        target.dispatchEvent(event);
    };

    const showSelectionContextMenu = () => {
        const editor = getEditor();
        const selection = editor?.getSelection();
        if (!editor || !selection || selection.isEmpty()) {
            return;
        }

        const savedSelection = new monaco.Selection(
            selection.selectionStartLineNumber,
            selection.selectionStartColumn,
            selection.positionLineNumber,
            selection.positionColumn);
        let clickedMenuItem = false;
        const rememberMenuInteraction = (event) => {
            clickedMenuItem = event.composedPath().some((element) =>
                element instanceof Element &&
                element.classList.contains('monaco-menu'));
        };
        document.addEventListener('pointerdown', rememberMenuInteraction, true);
        document.addEventListener('touchstart', rememberMenuInteraction, true);
        document.addEventListener('click', rememberMenuInteraction, true);
        editor.getAction('editor.action.showContextMenu')?.run();

        let sawMenu = Boolean(getVisibleContextMenu());
        const startedAt = performance.now();
        const restoreAfterClose = () => {
            if (getVisibleContextMenu()) {
                sawMenu = true;
            } else if (sawMenu) {
                document.removeEventListener('pointerdown', rememberMenuInteraction, true);
                document.removeEventListener('touchstart', rememberMenuInteraction, true);
                document.removeEventListener('click', rememberMenuInteraction, true);
                if (!clickedMenuItem) {
                    editor.setSelection(savedSelection);
                    editor.focus();
                }
                return;
            }

            if (performance.now() - startedAt < 5000) {
                requestAnimationFrame(restoreAfterClose);
            } else {
                document.removeEventListener('pointerdown', rememberMenuInteraction, true);
                document.removeEventListener('touchstart', rememberMenuInteraction, true);
                document.removeEventListener('click', rememberMenuInteraction, true);
            }
        };
        requestAnimationFrame(restoreAfterClose);
    };

    const stopEvent = (event) => {
        event.preventDefault();
        event.stopImmediatePropagation();
    };

    const handles = {
        start: document.createElement('button'),
        end: document.createElement('button'),
    };
    for (const [kind, handle] of Object.entries(handles)) {
        handle.type = 'button';
        handle.className = `mobile-selection-handle mobile-selection-handle-${kind}`;
        handle.setAttribute('aria-label', `Move selection ${kind}`);
        handle.tabIndex = -1;
        handle.hidden = true;
        document.body.append(handle);
    }

    const getTextBounds = (editor) => {
        const rect = editor.getDomNode().getBoundingClientRect();
        const layout = editor.getLayoutInfo();
        return {
            top: rect.top,
            bottom: rect.bottom,
            left: Math.max(rect.left, rect.left + layout.contentLeft),
            right: Math.min(rect.right, rect.left + layout.contentLeft + layout.contentWidth),
        };
    };

    const getPositionAtPoint = (editor, clientX, clientY) => {
        const bounds = getTextBounds(editor);
        const x = Math.max(bounds.left + 1, Math.min(bounds.right - 1, clientX));
        const y = Math.max(bounds.top + 1, Math.min(bounds.bottom - 1, clientY));
        return editor.getTargetAtClientPoint(x, y)?.position;
    };

    const hideSelectionHandles = () => {
        handles.start.hidden = true;
        handles.end.hidden = true;
    };

    const updateSelectionHandles = () => {
        const editor = getEditor();
        const selection = editor?.getSelection();
        if (!handlesEnabled ||
            !editor ||
            !selection ||
            selection.isEmpty()) {
            hideSelectionHandles();
            return;
        }

        const layout = editor.getLayoutInfo();
        const editorRect = editor.getDomNode().getBoundingClientRect();
        for (const [kind, position] of [
            ['start', selection.getStartPosition()],
            ['end', selection.getEndPosition()],
        ]) {
            const handle = handles[kind];
            const coordinates = editor.getScrolledVisiblePosition(position);
            handle.hidden = !coordinates ||
                coordinates.left < 0 ||
                coordinates.left > layout.width ||
                coordinates.top + coordinates.height < 0 ||
                coordinates.top > layout.height;
            if (!handle.hidden) {
                handle.style.left = `${editorRect.left + coordinates.left}px`;
                handle.style.top = `${editorRect.top + coordinates.top + coordinates.height}px`;
            }
        }
    };

    const updateDraggedSelection = () => {
        const editor = getEditor();
        if (!editor || !selectionDrag) {
            return;
        }

        const target = getPositionAtPoint(
            editor,
            selectionDrag.clientX,
            selectionDrag.clientY);
        if (!target) {
            return;
        }

        if (selectionDrag.kind === 'gesture') {
            const model = editor.getModel();
            const wordStart = selectionDrag.wordStart;
            const wordEnd = selectionDrag.wordEnd;
            if (!model || !wordStart || !wordEnd) {
                return;
            }

            const backwards = model.getOffsetAt(target) < model.getOffsetAt(selectionDrag.anchor);
            editor.setSelection(new monaco.Selection(
                backwards ? target.lineNumber : wordStart.lineNumber,
                backwards ? target.column : wordStart.column,
                backwards ? wordEnd.lineNumber : target.lineNumber,
                backwards ? wordEnd.column : target.column));
            return;
        }

        if (selectionDrag.kind === 'start') {
            editor.setSelection(new monaco.Selection(
                target.lineNumber,
                target.column,
                selectionDrag.anchor.lineNumber,
                selectionDrag.anchor.column));
        } else {
            editor.setSelection(new monaco.Selection(
                selectionDrag.anchor.lineNumber,
                selectionDrag.anchor.column,
                target.lineNumber,
                target.column));
        }
    };

    const edgeScrollAmount = (point, minimum, maximum, maxStep) => {
        if (point < minimum + edgeThreshold) {
            return -maxStep *
                Math.min(1, (minimum + edgeThreshold - point) / edgeThreshold);
        }
        if (point > maximum - edgeThreshold) {
            return maxStep *
                Math.min(1, (point - maximum + edgeThreshold) / edgeThreshold);
        }
        return 0;
    };

    const autoScrollSelection = () => {
        selectionDragFrame = 0;
        const editor = getEditor();
        if (!editor || !selectionDrag) {
            return;
        }

        const bounds = getTextBounds(editor);
        const lineHeight = editor.getOption(monaco.editor.EditorOption.lineHeight);
        const scrollTopDelta = edgeScrollAmount(
            selectionDrag.clientY,
            bounds.top,
            bounds.bottom,
            Math.max(6, lineHeight * 0.6));
        const scrollLeftDelta = edgeScrollAmount(
            selectionDrag.clientX,
            bounds.left,
            bounds.right,
            Math.max(6, lineHeight * 0.35));

        const previousScrollTop = editor.getScrollTop();
        const previousScrollLeft = editor.getScrollLeft();
        if (scrollTopDelta) {
            editor.setScrollTop(previousScrollTop + scrollTopDelta, 0);
        }
        if (scrollLeftDelta) {
            editor.setScrollLeft(previousScrollLeft + scrollLeftDelta, 0);
        }

        if (editor.getScrollTop() !== previousScrollTop ||
            editor.getScrollLeft() !== previousScrollLeft) {
            updateDraggedSelection();
        }

        selectionDragFrame = requestAnimationFrame(autoScrollSelection);
    };

    const startSelectionDrag = (drag) => {
        stopSelectionDrag();
        selectionDrag = drag;
        selectionDragFrame = requestAnimationFrame(autoScrollSelection);
    };

    const moveSelectionDrag = (clientX, clientY) => {
        if (!selectionDrag) {
            return;
        }
        selectionDrag.clientX = clientX;
        selectionDrag.clientY = clientY;
        updateDraggedSelection();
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
        handlesEnabled = true;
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
        startSelectionDrag({
            kind: 'gesture',
            anchor: gesture.anchor,
            wordStart: word
                ? new monaco.Position(gesture.anchor.lineNumber, word.startColumn)
                : gesture.anchor,
            wordEnd: word
                ? new monaco.Position(gesture.anchor.lineNumber, word.endColumn)
                : gesture.anchor,
            clientX: gesture.clientX,
            clientY: gesture.clientY,
        });
        updateSelectionHandles();
    };

    const onTouchStart = (/** @type {TouchEvent} */ event) => {
        const visibleContextMenu = getVisibleContextMenu();
        if (visibleContextMenu) {
            const inMenu = event.composedPath().some((element) =>
                element instanceof Element &&
                element.classList.contains('monaco-menu'));
            if (!inMenu) {
                stopEvent(event);
                closeSelectionContextMenu();
            }
            return;
        }

        if (event.target instanceof Element &&
            event.target.closest('.mobile-selection-handle')) {
            stopEvent(event);
            return;
        }

        clearGesture();
        stopSelectionDrag();

        if (getVisibleContextMenu()) {
            return;
        }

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
        const anchor = getPositionAtPoint(editor, touch.clientX, touch.clientY);
        if (!anchor) {
            return;
        }
        const selection = editor.getSelection();

        gesture = {
            active: false,
            anchor,
            identifier: touch.identifier,
            openMenuOnTap: Boolean(
                selection &&
                !selection.isEmpty() &&
                selection.containsPosition(anchor)),
            timer: 0,
            startX: touch.clientX,
            startY: touch.clientY,
            clientX: touch.clientX,
            clientY: touch.clientY,
            word: null,
        };
        gesture.timer = setTimeout(startSelection, longPressDelay);
    };

    const onTouchMove = (/** @type {TouchEvent} */ event) => {
        if (event.target instanceof Element &&
            event.target.closest('.mobile-selection-handle')) {
            stopEvent(event);
            return;
        }

        if (!gesture) {
            return;
        }

        const touch = getTrackedTouch(event.touches, gesture.identifier);
        if (!touch) {
            clearGesture();
            stopSelectionDrag();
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
        gesture.clientX = touch.clientX;
        gesture.clientY = touch.clientY;
        moveSelectionDrag(touch.clientX, touch.clientY);
    };

    const onTouchEnd = (/** @type {TouchEvent} */ event) => {
        if (event.target instanceof Element &&
            event.target.closest('.mobile-selection-handle')) {
            stopEvent(event);
            return;
        }
        const activeGesture = gesture;
        const editor = activeGesture ? getEditor() : null;
        clearGesture();
        stopSelectionDrag();
        if (editor) {
            stopEvent(event);
            editor.focus();
            if (!activeGesture.active && activeGesture.openMenuOnTap) {
                showSelectionContextMenu();
            } else if (!activeGesture.active) {
                editor.setPosition(activeGesture.anchor);
            }
        }
    };

    const onTouchCancel = (/** @type {TouchEvent} */ event) => {
        if (event.target instanceof Element &&
            event.target.closest('.mobile-selection-handle')) {
            stopEvent(event);
            if (selectionDrag?.kind === 'gesture') {
                clearGesture();
                stopSelectionDrag();
            }
            return;
        }
        clearGesture();
        stopSelectionDrag();
    };

    const onPointerEnd = (/** @type {PointerEvent} */ event) => {
        // The endpoint can move under the touch target before the initial gesture is released.
        if (event.pointerType === 'touch' &&
            selectionDrag?.kind === 'gesture') {
            clearGesture();
            stopSelectionDrag();
        }
    };

    const finishHandleDrag = (event, cancelled = false) => {
        if (!selectionDrag ||
            selectionDrag.pointerId !== event.pointerId) {
            return;
        }

        const moved = selectionDrag.moved;
        event.preventDefault();
        event.stopImmediatePropagation();
        stopSelectionDrag();
        const editor = getEditor();
        editor?.focus();
        if (!moved && !cancelled) {
            showSelectionContextMenu();
        }
    };

    for (const [kind, handle] of Object.entries(handles)) {
        handle.addEventListener('pointerdown', (event) => {
            if (getVisibleContextMenu()) {
                event.preventDefault();
                event.stopImmediatePropagation();
                closeSelectionContextMenu();
                return;
            }

            const editor = getEditor();
            const selection = editor?.getSelection();
            if (!editor || !selection || selection.isEmpty()) {
                return;
            }

            event.preventDefault();
            event.stopImmediatePropagation();
            handlesEnabled = true;
            handle.setPointerCapture(event.pointerId);
            startSelectionDrag({
                kind,
                moved: false,
                startX: event.clientX,
                startY: event.clientY,
                anchor: kind === 'start'
                    ? selection.getEndPosition()
                    : selection.getStartPosition(),
                pointerId: event.pointerId,
                clientX: event.clientX,
                clientY: event.clientY,
            });
        });
        handle.addEventListener('pointermove', (event) => {
            if (selectionDrag?.pointerId !== event.pointerId) {
                return;
            }
            event.preventDefault();
            event.stopImmediatePropagation();
            selectionDrag.moved ||= Math.hypot(
                event.clientX - selectionDrag.startX,
                event.clientY - selectionDrag.startY) > movementTolerance;
            moveSelectionDrag(event.clientX, event.clientY);
        });
        handle.addEventListener('pointerup', (event) =>
            finishHandleDrag(event));
        handle.addEventListener('pointercancel', (event) =>
            finishHandleDrag(event, true));
        handle.addEventListener('lostpointercapture', (event) => {
            if (selectionDrag?.pointerId === event.pointerId) {
                stopSelectionDrag();
            }
        });
    }

    document.addEventListener('touchstart', onTouchStart, { capture: true, passive: false });
    document.addEventListener('touchmove', onTouchMove, { capture: true, passive: false });
    document.addEventListener('touchend', onTouchEnd, { capture: true, passive: false });
    document.addEventListener('touchcancel', onTouchCancel, { capture: true, passive: true });
    document.addEventListener('pointercancel', onPointerEnd, true);

    const editor = getEditor();
    const editorListeners = editor ? [
        editor.onDidChangeCursorSelection(() => {
            const selection = editor.getSelection();
            if (!selection || selection.isEmpty()) {
                handles.start.hidden = true;
                handles.end.hidden = true;
            }
            updateSelectionHandles();
        }),
        editor.onDidScrollChange(updateSelectionHandles),
        editor.onDidLayoutChange(updateSelectionHandles),
        editor.onDidChangeConfiguration(updateSelectionHandles),
    ] : [];

    mobileTextSelectionDisposables.set(editorId, () => {
        clearGesture();
        stopSelectionDrag();
        editorListeners.forEach((listener) => listener.dispose());
        handles.start.remove();
        handles.end.remove();
        document.removeEventListener('touchstart', onTouchStart, true);
        document.removeEventListener('touchmove', onTouchMove, true);
        document.removeEventListener('touchend', onTouchEnd, true);
        document.removeEventListener('touchcancel', onTouchCancel, true);
        document.removeEventListener('pointercancel', onPointerEnd, true);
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
