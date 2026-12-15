// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

/** The place of a panel with fixed position, in pixels of the viewport. */
export interface PopoverPlacement {
    top: number
    left: number
    /** The height that the panel may take; the panel scrolls its content beyond it. */
    maxHeight: number
}

/** The distance between the trigger and the panel. */
const GAP = 6
/** The distance that the panel keeps from the edges of the viewport. */
const MARGIN = 8

/**
 * Places a panel below its trigger, starting at the left edge of the trigger. A panel that would reach past the right edge
 * of the viewport ends at the right edge of the trigger instead, and in both cases the panel stays within both edges of the
 * viewport. When the space below the trigger is too small for the panel and the space above it is larger, the panel
 * opens above the trigger. The panel takes at most the height of the chosen space and scrolls beyond it.
 */
export function placePopover(
    trigger: Pick<DOMRect, 'top' | 'bottom' | 'left' | 'right'>,
    panel: { width: number; height: number },
    viewport: { width: number; height: number },
): PopoverPlacement {
    let left = trigger.left
    if (left + panel.width > viewport.width - MARGIN) left = trigger.right - panel.width
    left = Math.max(MARGIN, Math.min(left, viewport.width - MARGIN - panel.width))

    const below = Math.max(0, viewport.height - trigger.bottom - GAP - MARGIN)
    const above = Math.max(0, trigger.top - GAP - MARGIN)
    if (panel.height <= below || below >= above) {
        return { top: trigger.bottom + GAP, left, maxHeight: below }
    }
    return { top: trigger.top - GAP - Math.min(panel.height, above), left, maxHeight: above }
}

/** The size of the viewport without scroll bars. */
export function viewportSize(): { width: number; height: number } {
    return { width: document.documentElement.clientWidth, height: document.documentElement.clientHeight }
}
