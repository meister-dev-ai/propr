<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
    <Teleport to="body">
        <button
            v-if="candidate && !pointerDown && !menu"
            ref="buttonRef"
            type="button"
            class="diff-selection-button"
            data-testid="diff-selection-comment"
            :style="{ left: `${buttonPosition.x}px`, top: `${buttonPosition.y}px` }"
            @mousedown.prevent
            @click="comment"
        >
            <i class="fi fi-rr-comment" aria-hidden="true"></i>
            Add comment
        </button>
        <div
            v-if="menu"
            ref="menuRef"
            class="diff-selection-menu"
            role="menu"
            aria-label="Selection"
            data-testid="diff-selection-menu"
            :style="{ left: `${menu.x}px`, top: `${menu.y}px` }"
            @keydown="onMenuKeydown"
            @contextmenu.prevent
        >
            <button type="button" role="menuitem" class="diff-selection-menu-item" data-testid="diff-selection-copy" @mousedown.prevent @click="copy">
                Copy
            </button>
            <button type="button" role="menuitem" class="diff-selection-menu-item" data-testid="diff-selection-add-comment" @mousedown.prevent @click="comment">
                Add inline comment
            </button>
        </div>
    </Teleport>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import { selectionQuote, selectionTarget } from '@/features/job-protocol/components/diffLineAnchor'
import type { BrowserLineComments, LineCommentTarget } from '@/features/reviews/browserLineComments'
import type { BrowserFile } from '@/features/reviews/composables/useRetainedPrData'

const props = defineProps<{
    /** The pane that holds the diffs of the files. */
    root: HTMLElement | null
    lineComments: BrowserLineComments
    /** The shown file with the path, or null. */
    fileOf: (path: string) => BrowserFile | null
}>()

/** A selection in the diff of one file that takes a comment. */
interface Candidate {
    file: BrowserFile
    target: LineCommentTarget
    /** The selected text of all selected lines, which Copy copies. */
    text: string
    /** The position after the end of the selection, in the coordinates of the window. */
    x: number
    y: number
}

const BUTTON_OFFSET = 6
const candidate = shallowRef<Candidate | null>(null)
const pointerDown = ref(false)
const menu = ref<{ x: number; y: number } | null>(null)
const buttonRef = ref<HTMLElement | null>(null)
const menuRef = ref<HTMLElement | null>(null)
let frame = 0
// Set by the ContextMenu key or Shift+F10 until the next pointer press, so the context menu event that follows the key
// acts on the selection wherever the browser places it.
let keyboardMenu = false

// The button stays inside the window, also for a selection that ends at its right edge.
const buttonPosition = computed(() => {
    const current = candidate.value
    if (!current) return { x: 0, y: 0 }
    return { x: Math.max(4, Math.min(current.x, window.innerWidth - 140)), y: Math.max(4, Math.min(current.y + BUTTON_OFFSET, window.innerHeight - 36)) }
})

function sectionOf(node: Node): Element | null {
    const element = node instanceof Element ? node : node.parentElement
    return element?.closest('[data-testid="browser-diff-section"]') ?? null
}

/** The selection as a comment on lines, when it lies in the diff of one file that takes comments on its lines. */
function read(): Candidate | null {
    const root = props.root
    const selection = document.getSelection()
    if (!root || !selection || selection.isCollapsed || selection.rangeCount === 0) return null
    const range = selection.getRangeAt(0)
    const section = sectionOf(range.startContainer)
    if (!section || !root.contains(section) || sectionOf(range.endContainer) !== section) return null
    const file = props.fileOf(section.getAttribute('data-diff-file-path') ?? '')
    const viewer = section.querySelector('[data-testid="diff-viewer"]')
    if (!file || !viewer || !props.lineComments.enabled(file)) return null
    const selected = selectionTarget(selection, viewer)
    if (!selected) return null
    const quote = selectionQuote(selected.lines)
    const rects = range.getClientRects()
    const end = rects.length > 0 ? rects[rects.length - 1]! : range.getBoundingClientRect()
    const { lines, ...anchor } = selected
    return {
        file,
        target: { ...anchor, quote: quote.text, quoteNote: quote.note, selectedLines: lines.length },
        text: lines.join('\n'),
        x: end.right,
        y: end.bottom,
    }
}

function update(): void {
    frame = 0
    candidate.value = read()
    if (!candidate.value) menu.value = null
}

// The selection, the pointer and the scrolling change many times per frame, so the selection is read once per frame.
function schedule(): void {
    if (frame) return
    if (typeof requestAnimationFrame === 'undefined') update()
    else frame = requestAnimationFrame(update)
}

function ownElement(target: EventTarget | null): boolean {
    return target instanceof Node && (!!buttonRef.value?.contains(target) || !!menuRef.value?.contains(target))
}

function onPointerDown(event: PointerEvent): void {
    if (ownElement(event.target)) return
    keyboardMenu = false
    pointerDown.value = true
    menu.value = null
}

function onPointerUp(event: PointerEvent): void {
    if (ownElement(event.target)) return
    pointerDown.value = false
    schedule()
}

function openMenu(x: number, y: number, focusFirst: boolean): void {
    menu.value = { x: Math.max(4, Math.min(x, window.innerWidth - 200)), y: Math.max(4, Math.min(y, window.innerHeight - 90)) }
    if (focusFirst) void nextTick(() => menuRef.value?.querySelector<HTMLElement>('[role="menuitem"]')?.focus())
}

/** Whether a point of the window lies on the selected text. */
function onSelection(x: number, y: number): boolean {
    const selection = document.getSelection()
    if (!selection || selection.rangeCount === 0) return false
    return [...selection.getRangeAt(0).getClientRects()].some((rect) => x >= rect.left && x <= rect.right && y >= rect.top && y <= rect.bottom)
}

// A right click inside the selection opens the menu at the pointer. A right click elsewhere leaves the context menu to
// the browser, because it does not concern the selection. A context menu from the keyboard opens the menu at the end of
// the selection.
function onContextMenu(event: MouseEvent): void {
    const fromKeyboard = keyboardMenu || (event.clientX === 0 && event.clientY === 0)
    keyboardMenu = false
    const current = read()
    candidate.value = current
    if (!current || (!fromKeyboard && !onSelection(event.clientX, event.clientY))) return
    event.preventDefault()
    openMenu(fromKeyboard ? current.x : event.clientX, fromKeyboard ? current.y + BUTTON_OFFSET : event.clientY, fromKeyboard)
}

function onKeydown(event: KeyboardEvent): void {
    if (event.key !== 'ContextMenu' && !(event.key === 'F10' && event.shiftKey)) return
    keyboardMenu = true
    const current = read()
    candidate.value = current
    if (!current) return
    event.preventDefault()
    openMenu(current.x, current.y + BUTTON_OFFSET, true)
}

function closeMenu(): void {
    menu.value = null
    props.root?.focus({ preventScroll: true })
}

function onMenuKeydown(event: KeyboardEvent): void {
    const items = [...(menuRef.value?.querySelectorAll<HTMLElement>('[role="menuitem"]') ?? [])]
    const index = items.indexOf(document.activeElement as HTMLElement)
    if (event.key === 'Escape') {
        event.preventDefault()
        closeMenu()
    } else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault()
        const step = event.key === 'ArrowDown' ? 1 : items.length - 1
        items[(index + step) % items.length]?.focus()
    } else if (event.key === 'Tab') {
        menu.value = null
    }
}

function comment(): void {
    const current = candidate.value ?? read()
    menu.value = null
    candidate.value = null
    if (!current) return
    document.getSelection()?.removeAllRanges()
    props.lineComments.open(current.file, current.target)
}

async function copy(): Promise<void> {
    const text = candidate.value?.text ?? ''
    closeMenu()
    try {
        await navigator.clipboard.writeText(text)
    } catch {
        // Without the clipboard API, the browser copies the selection itself.
        document.execCommand('copy')
    }
}

// The listeners follow the pane, which appears once the files are loaded.
watch(() => props.root, (root, previous) => {
    previous?.removeEventListener('contextmenu', onContextMenu)
    previous?.removeEventListener('keydown', onKeydown)
    root?.addEventListener('contextmenu', onContextMenu)
    root?.addEventListener('keydown', onKeydown)
    schedule()
}, { immediate: true })

onMounted(() => {
    document.addEventListener('selectionchange', schedule)
    document.addEventListener('pointerdown', onPointerDown)
    document.addEventListener('pointerup', onPointerUp)
    document.addEventListener('scroll', schedule, true)
})

onBeforeUnmount(() => {
    if (frame && typeof cancelAnimationFrame !== 'undefined') cancelAnimationFrame(frame)
    document.removeEventListener('selectionchange', schedule)
    document.removeEventListener('pointerdown', onPointerDown)
    document.removeEventListener('pointerup', onPointerUp)
    document.removeEventListener('scroll', schedule, true)
    props.root?.removeEventListener('contextmenu', onContextMenu)
    props.root?.removeEventListener('keydown', onKeydown)
})
</script>

<style scoped>
.diff-selection-button {
    position: fixed;
    z-index: 30;
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    padding: 0.25rem 0.6rem;
    border: 1px solid var(--color-accent);
    border-radius: var(--radius-xs);
    background: var(--color-surface-raised, var(--color-surface));
    color: var(--color-text);
    font: inherit;
    font-size: 0.78rem;
    box-shadow: 0 4px 14px rgb(0 0 0 / 35%);
    cursor: pointer;
}

.diff-selection-button:hover {
    color: var(--color-accent);
}

.diff-selection-menu {
    position: fixed;
    z-index: 31;
    display: flex;
    flex-direction: column;
    min-width: 11rem;
    padding: 0.25rem;
    border: 1px solid var(--color-border);
    border-radius: var(--radius-sm);
    background: var(--color-surface-raised, var(--color-surface));
    box-shadow: 0 6px 18px rgb(0 0 0 / 40%);
}

.diff-selection-menu-item {
    padding: 0.35rem 0.6rem;
    border: 0;
    border-radius: var(--radius-xs);
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 0.82rem;
    text-align: left;
    cursor: pointer;
}

.diff-selection-menu-item:hover,
.diff-selection-menu-item:focus-visible {
    background: var(--color-accent-soft, rgb(255 255 255 / 8%));
    outline: none;
}
</style>
