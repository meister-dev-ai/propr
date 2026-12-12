<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
  <dialog
    v-if="open"
    ref="dialog"
    class="confirm-dialog-frame"
    role="alertdialog"
    :aria-labelledby="`${id}-message`"
    tabindex="-1"
    @keydown="onKeydown"
    @cancel="onCancel"
  >
    <div class="confirm-dialog">
      <p :id="`${id}-message`">{{ message }}</p>
      <div class="confirm-dialog-actions">
        <button ref="cancelButton" type="button" class="btn-secondary" @click="$emit('cancel')">{{ cancelLabel }}</button>
        <button type="button" class="btn-danger" @click="$emit('confirm')">{{ confirmLabel }}</button>
      </div>
    </div>
  </dialog>
</template>

<script setup lang="ts">
import { ref, useId } from 'vue'
import { useModalDialog } from '@/composables/useModalDialog'

const props = withDefaults(defineProps<{
  open: boolean
  message: string
  confirmLabel?: string
  cancelLabel?: string
}>(), {
  confirmLabel: 'Confirm',
  cancelLabel: 'Cancel',
})

const emit = defineEmits<{
  confirm: []
  cancel: []
}>()

const id = useId()

// The dialog opens as a modal with the focus on Cancel, because the confirmed action may not be reversible. Escape
// cancels, and the focus returns to the element that had it before the dialog opened. The message names the dialog, so
// a screen reader reads it when the dialog opens. The buttons follow the other dialogs of the app: Cancel first as a
// secondary button, the confirmation last.
const cancelButton = ref<HTMLButtonElement>()
const { dialog, onKeydown, onCancel } = useModalDialog(() => props.open, () => emit('cancel'), cancelButton)
</script>

<style scoped>
.confirm-dialog-frame {
  max-width: none;
  margin: auto;
  padding: 0;
  border: none;
  background: transparent;
  color: var(--color-text);
}

.confirm-dialog-frame::backdrop {
  background: rgba(0, 0, 0, 0.7);
  backdrop-filter: blur(4px);
}
</style>
