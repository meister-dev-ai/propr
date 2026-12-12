<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<script setup lang="ts">
/** The settings that only an agent has: its tool groups, its skills, and the preferred model with a reasoning level. */
import { computed, useId } from 'vue'
import { ownerLabel, TOOL_GROUPS, type AiDefinitionChoices, type AiDefinitionDraft } from '@/features/chat/definitions/aiDefinitionDraft'
import ReasoningLevelSelect from '@/features/clients/components/ReasoningLevelSelect.vue'
import type { AiDefinitionSummary, ChatToolGroup } from '@/services/aiDefinitionsService'

const props = defineProps<{
  draft: AiDefinitionDraft
  choices: AiDefinitionChoices
  skills: AiDefinitionSummary[]
}>()
const emit = defineEmits<{ change: [part: Partial<AiDefinitionDraft>] }>()

const id = useId()
const model = computed(() => props.choices.models.find((entry) => entry.id === props.draft.configuredModelId))
// A stored skill or model that is gone stays visible, so an administrator can remove it.
const goneSkills = computed(() => props.draft.skillIds.filter((skill) => !props.skills.some((entry) => entry.id === skill)))
const modelGone = computed(() => !!props.draft.configuredModelId && !model.value)

function toggle<T>(list: T[], entry: T, checked: boolean): T[] {
  return checked ? [...list, entry] : list.filter((value) => value !== entry)
}

function setGroup(group: ChatToolGroup, checked: boolean): void {
  emit('change', { toolGroups: toggle(props.draft.toolGroups, group, checked) })
}

function setSkill(skill: string, checked: boolean): void {
  emit('change', { skillIds: toggle(props.draft.skillIds, skill, checked) })
}
</script>

<template>
  <div class="ai-agent-fields">
    <div data-testid="ai-agent-tools">
      <h4 class="field-section-label">Tools</h4>
      <p class="ai-agent-hint">The agent reads data with the selected groups. The chat scope of the client still limits which data the tools read.</p>
      <label v-for="entry in TOOL_GROUPS" :key="entry.group" class="ai-agent-choice">
        <input
          type="checkbox"
          :checked="draft.toolGroups.includes(entry.group)"
          :data-testid="`ai-agent-tools-${entry.group}`"
          @change="setGroup(entry.group, ($event.target as HTMLInputElement).checked)"
        />
        <span>{{ entry.label }}</span>
        <span v-if="entry.group === 'proCursor' && !choices.proCursorAvailable" class="muted ai-agent-note">This installation has no ProCursor sources.</span>
      </label>
    </div>

    <div data-testid="ai-agent-skills">
      <h4 class="field-section-label">Skills</h4>
      <label class="ai-agent-choice">
        <input type="radio" :name="`${id}-skills`" :checked="draft.skillMode === 'all'" data-testid="ai-agent-skills-all" @change="emit('change', { skillMode: 'all' })" />
        <span>Every skill that the client can use</span>
      </label>
      <label class="ai-agent-choice">
        <input
          type="radio"
          :name="`${id}-skills`"
          :checked="draft.skillMode === 'selected'"
          data-testid="ai-agent-skills-selected"
          @change="emit('change', { skillMode: 'selected' })"
        />
        <span>Selected skills</span>
      </label>
      <div v-if="draft.skillMode === 'selected'" class="ai-agent-list">
        <label v-for="skill in skills" :key="skill.id" class="ai-agent-choice">
          <input
            type="checkbox"
            :checked="draft.skillIds.includes(skill.id!)"
            data-testid="ai-agent-skill"
            :data-name="skill.name"
            @change="setSkill(skill.id!, ($event.target as HTMLInputElement).checked)"
          />
          <span>{{ skill.name }}</span>
          <span class="chip chip-sm chip-muted">{{ ownerLabel(skill) }}</span>
          <span v-if="!skill.enabled || !skill.available" class="chip chip-sm chip-warning" data-testid="ai-agent-skill-off">Switched off</span>
        </label>
        <label v-for="skill in goneSkills" :key="skill" class="ai-agent-choice">
          <input type="checkbox" checked data-testid="ai-agent-skill-gone" @change="setSkill(skill, false)" />
          <span>Deleted skill</span>
          <span class="chip chip-sm chip-warning">No effect</span>
        </label>
      </div>
    </div>

    <div class="ai-agent-model">
      <div class="form-field">
        <label :for="`${id}-model`">Preferred model (optional)</label>
        <select
          :id="`${id}-model`"
          :value="draft.configuredModelId ?? ''"
          data-testid="ai-agent-model"
          @change="emit('change', { configuredModelId: ($event.target as HTMLSelectElement).value || null, reasoningLevel: null })"
        >
          <option value="">Default chat model of the client</option>
          <option v-if="modelGone" :value="draft.configuredModelId">
            {{ choices.modelsLoading ? 'Loading the model…' : 'A model that is not available any more' }}
          </option>
          <option v-for="entry in choices.models" :key="entry.id" :value="entry.id">{{ entry.name }} ({{ entry.connectionName }})</option>
        </select>
      </div>
      <div v-if="draft.configuredModelId" class="form-field">
        <label :for="`${id}-level`">Reasoning level</label>
        <ReasoningLevelSelect
          :id="`${id}-level`"
          :model-value="draft.reasoningLevel"
          :levels="model?.reasoningLevels ?? null"
          :inherited-level="model?.defaultReasoningLevel ?? null"
          inherited-from="the model"
          test-id="ai-agent-level"
          @update:model-value="emit('change', { reasoningLevel: $event })"
        />
      </div>
    </div>
    <p class="ai-agent-hint">
      The chat proposes the preferred model when a user selects the agent, if the model is a chat model of the client. The
      user can select another chat model.
    </p>
  </div>
</template>

<style scoped>
.ai-agent-fields {
  display: grid;
  gap: 1rem;
}

.ai-agent-fields h4 {
  margin: 0 0 0.35rem;
}

.ai-agent-hint {
  margin: 0 0 0.4rem;
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.ai-agent-choice {
  display: flex;
  align-items: center;
  gap: 0.6rem;
  margin: 0 0 0.35rem;
  font-size: 0.9rem;
  font-weight: 400;
  color: var(--color-text);
}

.ai-agent-note {
  font-size: 0.82rem;
}

.ai-agent-list {
  max-height: 14rem;
  margin: 0.35rem 0 0 1.6rem;
  overflow-y: auto;
}

.ai-agent-model {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(16rem, 1fr));
  gap: 1rem;
}

.ai-agent-model .form-field {
  margin: 0;
}
</style>
