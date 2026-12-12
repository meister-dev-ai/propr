<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->

<template>
  <div class="ai-config-tab">
    <!-- The subnavigation lives in the client sidebar (like the SCM-provider detail), so entering the AI
         area swaps the left menu instead of nesting a second column inside the content. It is teleported only
         while this tab is active, so it never leaks into the sidebar of another tab. -->
    <Teleport to="#provider-sidebar-target">
      <div v-if="active" class="sidebar-nav ai-config-subnav">
        <button type="button" class="back-link ai-config-back" @click="emit('exit')">
          <i class="fi fi-rr-arrow-left"></i> Back to configuration
        </button>
        <div class="sidebar-nav-group">
          <h4>AI configuration</h4>
          <button type="button" class="sidebar-nav-link" :class="{ active: subView === 'connections' }" data-testid="ai-subnav-connections" @click="subView = 'connections'">
            <i class="fi fi-rr-plug"></i> Connections
          </button>
          <button type="button" class="sidebar-nav-link" :class="{ active: subView === 'logical-models' }" data-testid="ai-subnav-logical-models" @click="subView = 'logical-models'">
            <i class="fi fi-rr-cube"></i> Logical models
          </button>
          <button type="button" class="sidebar-nav-link" :class="{ active: subView === 'purposes' }" data-testid="ai-subnav-purposes" @click="subView = 'purposes'">
            <i class="fi fi-rr-bullseye-pointer"></i> Purposes
          </button>
          <button type="button" class="sidebar-nav-link" :class="{ active: subView === 'passes' }" data-testid="ai-subnav-passes" @click="subView = 'passes'">
            <i class="fi fi-rr-layers"></i> Review passes
          </button>
          <button v-if="chatOffered" type="button" class="sidebar-nav-link" :class="{ active: subView === 'chat-models' }" data-testid="ai-subnav-chat-models" @click="subView = 'chat-models'">
            <i class="fi fi-rr-comments"></i> Chat models
          </button>
        </div>
      </div>
    </Teleport>

    <div class="ai-config-content">
        <section v-show="subView === 'connections'" class="section-card ai-connections-tab">
          <div class="section-card-header ai-connections-header">
            <div>
              <h3>Connections</h3>
              <p class="muted ai-connections-subtitle">
                Configure a provider profile, discover or enter its models, verify, then activate. Models are assigned to purposes and passes from the other sections.
              </p>
            </div>
            <div class="ai-toolbar">
              <button class="btn-secondary btn-sm" :disabled="loading" @click="refreshProfiles">Refresh</button>
              <button class="btn-primary btn-sm" @click="openCreateEditor">Add Profile</button>
            </div>
          </div>

          <div v-if="loading && profiles.length === 0" class="section-card-body">
            <p class="muted">Loading AI providers…</p>
          </div>
          <div v-else class="section-card-body ai-shell">
            <p v-if="loadError" class="error">{{ loadError }}</p>

      <div class="ai-list-shell">
        <p v-if="profiles.length === 0" class="muted ai-list-empty" data-testid="ai-connections-empty">
          No AI connections yet. Use <strong>Add Profile</strong> to create one.
        </p>
        <p v-else class="muted ai-list-hint">
          Select a profile to inspect its models, verification state, and provider details.
        </p>

        <div v-if="profiles.length > 0" class="ai-profile-list">
          <article
            v-for="profile in profiles"
            :key="profile.id"
            class="ai-profile-card"
            role="button"
            tabindex="0"
            @click="openEditEditor(profile)"
            @keydown.enter="openEditEditor(profile)"
            @keydown.space.prevent="openEditEditor(profile)"
          >
            <div class="ai-profile-card-header">
              <div>
                <h4>{{ profile.displayName || 'Unnamed profile' }}</h4>
                <p class="ai-profile-url">{{ profile.baseUrl }}</p>
              </div>
              <div class="ai-chip-row">
                <span class="chip chip-sm chip-muted">{{ providerLabel(profile.providerKind) }}</span>
                <span
                  v-if="connectionAvailability(profile)"
                  class="chip chip-sm chip-danger"
                  data-testid="ai-provider-unavailable"
                >
                  Unavailable
                </span>
                <span :class="['chip', 'chip-sm', profile.isActive ? 'chip-success' : 'chip-muted']">
                  {{ profile.isActive ? 'Active' : 'Inactive' }}
                </span>
                <span :class="verificationChipClass(profile.verification?.status)">
                  {{ verificationLabel(profile.verification?.status) }}
                </span>
              </div>
            </div>

            <div class="ai-profile-summary-grid">
              <div>
                <span class="summary-label">Auth Mode</span>
                <strong>{{ authModeLabel(profile.authMode) }}</strong>
              </div>
              <!-- The models the profile carries, not the purpose bindings it used to: purposes and passes are
                   assigned through logical models now, so a per-profile binding list would read as "None" on
                   every profile no matter how it is used. -->
              <div class="models-summary-col">
                <span class="summary-label">Models</span>
                <div class="ai-model-tags">
                  <span
                    v-for="model in (profile.configuredModels ?? [])"
                    :key="model.id || model.remoteModelId || ''"
                    class="chip chip-sm"
                    :title="model.remoteModelId || ''"
                  >
                    {{ model.displayName || model.remoteModelId }}
                  </span>
                  <span v-if="(profile.configuredModels ?? []).length === 0" class="muted" style="font-size: 0.8rem">None configured</span>
                </div>
              </div>
            </div>



            <p v-if="profile.verification?.summary" class="ai-verification-summary">
              {{ profile.verification.summary }}
            </p>

            <div v-if="connectionAvailability(profile)" class="ai-unavailable-note" data-testid="ai-unavailable-note">
              <p class="ai-unavailable-reason">{{ unavailableReasonText(connectionAvailability(profile)) }}</p>
              <p class="ai-unavailable-remedy">{{ unavailableRemedyText(connectionAvailability(profile)) }}</p>
            </div>

            <div class="ai-profile-actions" @click.stop>
              <!-- One button per operation the family declares, labelled as the family labels it. This markup
                   names no family, so a family this console has never seen is operable too. -->
              <button
                v-for="action in declaredActionsFor(profile)"
                :key="action.id ?? ''"
                class="btn-secondary btn-sm"
                :disabled="
                  busyConnectionId === profile.id ||
                  Boolean(connectionAvailability(profile)) ||
                  isActionRunActive
                "
                :data-testid="`ai-action-${action.id}`"
                @click="openDeclaredAction(profile, action)"
              >
                {{ action.label }}
              </button>
              <button
                v-if="!connectionAvailability(profile)"
                class="btn-secondary btn-sm"
                :disabled="busyConnectionId === profile.id"
                data-testid="ai-verify"
                @click="handleVerify(profile)"
              >
                Verify
              </button>
              <button
                v-if="!profile.isActive && !connectionAvailability(profile)"
                class="btn-secondary btn-sm"
                :disabled="busyConnectionId === profile.id"
                data-testid="ai-activate"
                @click="handleActivate(profile)"
              >
                Activate
              </button>
              <!-- Deactivate stays available on an unavailable profile: an operator can still take it out of
                   use while its family is missing. -->
              <button
                v-if="profile.isActive"
                class="btn-secondary btn-sm"
                :disabled="busyConnectionId === profile.id"
                data-testid="ai-deactivate"
                @click="handleDeactivate(profile)"
              >
                Deactivate
              </button>
              <button
                class="btn-danger btn-sm"
                :disabled="busyConnectionId === profile.id"
                data-testid="ai-delete"
                @click="confirmDelete(profile)"
              >
                Delete
              </button>
            </div>
          </article>
        </div>
      </div>

      <ModalDialog
        :isOpen="!showListView"
        :title="editor.mode === 'edit' ? 'Edit AI provider' : 'Add AI provider'"
        @update:isOpen="open => { if (!open) { goBackToList() } }"
      >
      <div class="ai-detail-shell">
        <div class="ai-editor-card">
          <div class="ai-editor-header">
            <div>
              <h4>{{ editor.mode === 'edit' ? 'Edit AI Provider' : 'Create AI Provider' }}</h4>
              <p class="muted">
                Configure the provider connection and its models. Assign those models to purposes and review passes
                from the Purposes and Review passes sections.
              </p>
            </div>
          </div>

          <p v-if="saveError" class="error">{{ saveError }}</p>
          <p v-if="discoveryMessage" class="muted ai-discovery-message">{{ discoveryMessage }}</p>

          <div class="ai-form-grid">
            <label class="form-field">
              <span>Display Name</span>
              <input v-model="editor.displayName" data-testid="ai-display-name" type="text" :placeholder="guidance.namePlaceholder" />
            </label>

            <label class="form-field">
              <span>Provider</span>
              <select v-model="editor.providerKind" data-testid="ai-provider-kind" @change="handleProviderKindChange">
                <option v-for="option in availableProviderOptions" :key="option.value" :value="option.value">{{ option.label }}</option>
              </select>
              <small v-if="providersRestricted" class="field-hint-inline" data-testid="ai-provider-restricted-hint">
                Your tenant permits only these provider families.
              </small>
            </label>

            <label class="form-field ai-form-grid-full">
              <span>Base URL</span>
              <input v-model="editor.baseUrl" data-testid="ai-base-url" type="text" :placeholder="guidance.baseUrlPlaceholder" />
              <small class="field-hint-inline" data-testid="ai-base-url-hint">{{ guidance.baseUrlHint }}</small>
            </label>

            <label class="form-field">
              <span>Authentication</span>
              <select v-model="editor.authMode" data-testid="ai-auth-mode">
                <option v-for="option in authModeOptions" :key="option.value" :value="option.value">{{ option.label }}</option>
              </select>
            </label>

            <ProviderCredentialFieldInputs
              :fields="credentialFields"
              :values="editor.credentials"
              @update="(name: string, value: string) => (editor.credentials[name] = value)"
            />

            <!-- The fields the selected family declares. Every family compiled into this build declares none,
                 so this renders nothing for them; their address, credential and verification state have their
                 own fields above. -->
            <template v-for="field in visibleDeclaredFields" :key="field.name">
              <ProviderComputedFieldValue
                v-if="field.isComputed"
                :field="field"
                :test-id="`ai-declared-${field.name}`"
                :value="computedDeclaredValues[field.name!]?.value ?? ''"
                :refusal="computedDeclaredValues[field.name!]?.refusal"
              />

              <ProviderDeclaredFieldInput
                v-else
                v-model="editor.declaredValues[field.name!]"
                :field="field"
                :test-id="`ai-declared-${field.name}`"
                :placeholder="declaredPlaceholder(field)"
                :error="declaredFieldError(field.name)"
                :note="storedSecretNote(field)"
              />
            </template>

            <label class="form-field">
              <span>Discovery Mode</span>
              <select v-model="editor.discoveryMode" data-testid="ai-discovery-mode">
                <option value="providerCatalog">Provider Catalog</option>
                <option value="manualOnly">Manual Only</option>
              </select>
            </label>

            <div class="form-field ai-form-grid-full ai-probe-row">
              <button
                type="button"
                class="btn-secondary btn-sm"
                :disabled="probing || !canProbe"
                data-testid="ai-probe-connection"
                @click="handleProbeConnection"
              >
                <i class="fi fi-rr-plug"></i> {{ probing ? 'Testing…' : 'Test connection' }}
              </button>
              <small v-if="canProbe" class="field-hint-inline">
                Checks the endpoint and the API key in this form without saving them, so a wrong key surfaces
                before it is stored.
              </small>
              <small v-else class="field-hint-inline" data-testid="ai-probe-needs-credential">
                Tests the API key in this form, so enter one to use it. A saved key is never shown again — to
                re-check the one already stored, save and use <strong>Verify</strong>.
              </small>
              <p
                v-if="probeMessage"
                :class="probeFailed ? 'error' : 'success-text'"
                data-testid="ai-probe-result"
              >
                {{ probeMessage }}
              </p>
            </div>
          </div>

          <div class="ai-subsection ai-advanced-section">
            <!-- Open by itself for a family that cannot work without one of these, so a required setting is
                 never hidden behind a section labelled optional. -->
            <details class="advanced-settings-details" :open="advancedSettingsOpen || !!guidance.requiredQueryParam" @toggle="advancedSettingsOpen = ($event.target as HTMLDetailsElement).open">
              <summary class="advanced-settings-summary">
                <div class="summary-content">
                  <h5>Advanced Settings</h5>
                  <p class="muted" data-testid="ai-advanced-subtitle">
                    {{ guidance.requiredQueryParam
                      ? `This provider needs a ${guidance.requiredQueryParam} query parameter; headers and other parameters are optional.`
                      : 'Optional provider or gateway overrides such as fixed api-version query parameters or custom proxy headers.' }}
                  </p>
                </div>
                <i class="fi" :class="advancedSettingsOpen ? 'fi-rr-angle-up' : 'fi-rr-angle-down'"></i>
              </summary>

              <div class="ai-form-grid ai-advanced-settings-body">
                <label class="form-field ai-form-grid-full">
                  <span>Default Headers</span>
                  <textarea v-model="editor.defaultHeadersText" rows="3" placeholder="Header-Name=value"></textarea>
                </label>

                <label class="form-field ai-form-grid-full">
                  <span>Default Query Parameters</span>
                  <textarea v-model="editor.defaultQueryParamsText" rows="3" :placeholder="guidance.queryParamPlaceholder"></textarea>
                </label>
              </div>
            </details>
          </div>

          <div class="ai-subsection">
            <div class="ai-subsection-header">
              <div>
                <h5>Manage Models</h5>
                <p class="muted">Discover from the provider or add them manually. Embedding models require tokenizer and vector metadata.</p>
              </div>
              <div class="ai-toolbar">
                <button v-if="editor.discoveryMode === 'providerCatalog'" class="btn-secondary btn-sm" :disabled="discovering" @click="handleDiscoverModels">
                  <i class="fi fi-rr-search"></i> {{ discovering ? 'Discovering…' : 'Discover Models' }}
                </button>
                <button class="btn-primary btn-sm" @click="addModel">
                  <i class="fi fi-rr-plus"></i> Add Model
                </button>
              </div>
            </div>

            <div v-if="editor.models.length === 0" class="ai-empty-inline">
              <p class="muted">No models configured yet.</p>
            </div>

            <div v-else class="compact-model-list">
              <div v-for="(model, index) in editor.models" :key="model.localId" class="ai-model-row" :class="{ 'is-editing': editingModelId === model.localId }">
                
                <!-- View Mode -->
                <div class="model-summary-row" v-if="editingModelId !== model.localId">
                  <div class="model-info">
                    <strong class="model-display-name">{{ model.displayName || model.remoteModelId || `Model ${index + 1}` }}</strong>
                    <span class="muted model-remote-id">{{ model.remoteModelId }}</span>
                    <span class="chip chip-sm chip-muted">{{ model.kind === 'embedding' ? 'Embedding' : 'Chat' }}</span>
                  </div>
                  <div class="model-actions">
                    <button class="btn-secondary btn-xs" @click.prevent="editingModelId = model.localId">Edit</button>
                    <button class="btn-danger btn-xs" @click.prevent="removeModel(model.localId)">Remove</button>
                  </div>
                </div>

                <!-- Edit Mode -->
                <div class="model-edit-form" v-else>
                  <div class="ai-model-row-header">
                    <div style="font-weight: 600; font-size: 0.95rem;">Edit Model</div>
                    <div class="ai-model-row-actions">
                      <button class="btn-primary btn-xs" @click.prevent="editingModelId = null">Done</button>
                      <button class="btn-danger btn-xs" @click.prevent="removeModel(model.localId)">Remove</button>
                    </div>
                  </div>

                  <ModelCatalogPicker
                    :load-providers="() => listCatalogProviders(clientId)"
                    :load-models="(providerId) => listCatalogModels(clientId, providerId)"
                    @pick="(entry) => applyCatalogEntryToModel(model, entry)"
                  />

                  <div class="ai-form-grid ai-form-grid-compact">
                    <label class="form-field">
                      <span>Remote Model ID</span>
                      <input v-model="model.remoteModelId" :data-testid="`ai-model-id-${index}`" type="text" placeholder="gpt-4.1-mini" />
                    </label>

                    <label class="form-field">
                      <span>Display Name</span>
                      <input v-model="model.displayName" type="text" placeholder="GPT-4.1 Mini" />
                    </label>

                    <label class="form-field">
                      <span>Workload</span>
                      <select v-model="model.kind">
                        <option value="chat">Chat</option>
                        <option value="embedding">Embedding</option>
                      </select>
                    </label>

                    <template v-if="model.kind === 'embedding'">
                      <label class="form-field">
                        <span>Tokenizer</span>
                        <input v-model="model.tokenizerName" type="text" placeholder="cl100k_base" />
                      </label>

                      <label class="form-field">
                        <span>Max Input Tokens</span>
                        <input v-model="model.maxInputTokens" type="number" min="1" placeholder="8192" />
                      </label>

                      <label class="form-field">
                        <span>Embedding Dimensions</span>
                        <input v-model="model.embeddingDimensions" type="number" min="64" max="4096" placeholder="3072" />
                      </label>
                    </template>

                    <template v-else>
                      <label class="form-field">
                        <span>Max Context Tokens</span>
                        <input v-model="model.maxContextTokens" type="number" min="1" placeholder="128000 (default)" />
                      </label>
                    </template>

                    <label class="form-field">
                      <span>Input Cost / 1M (USD)</span>
                      <input v-model="model.inputCostPer1MUsd" type="number" min="0" step="0.000001" placeholder="e.g. 2.50" />
                    </label>

                    <label class="form-field">
                      <span>Output Cost / 1M (USD)</span>
                      <input v-model="model.outputCostPer1MUsd" type="number" min="0" step="0.000001" placeholder="e.g. 10.00" />
                    </label>

                    <label v-if="model.kind === 'chat'" class="form-field">
                      <span>Cached Input Cost / 1M (USD)</span>
                      <input v-model="model.cachedInputCostPer1MUsd" type="number" min="0" step="0.000001" placeholder="e.g. 1.25 (optional)" />
                    </label>

                    <label v-if="model.kind === 'chat'" class="form-field">
                      <span>Cache Write Cost / 1M (USD)</span>
                      <input v-model="model.cacheWriteCostPer1MUsd" type="number" min="0" step="0.000001" placeholder="e.g. 3.75 (optional)" />
                    </label>
                  </div>

                  <div v-if="model.kind === 'chat'" class="ai-model-toggles">
                    <label class="checkbox-field">
                      <input v-model="model.supportsStructuredOutput" type="checkbox" />
                      <span>Structured Output</span>
                    </label>
                    <label class="checkbox-field">
                      <input v-model="model.supportsToolUse" type="checkbox" />
                      <span>Tool Use</span>
                    </label>
                  </div>
                  <!-- The levels go through setReasoningLevels, which clears a default level the new levels do not hold. -->
                  <ReasoningLevelsField
                    v-if="model.kind === 'chat'"
                    :levels="model.reasoningLevels"
                    v-model:source="model.reasoningLevelsSource"
                    v-model:detect="model.detectReasoningLevels"
                    class="ai-model-reasoning-levels"
                    :test-id="`ai-model-reasoning-levels-${index}`"
                    @update:levels="setReasoningLevels(model, $event)"
                  />
                  <label v-if="model.kind === 'chat'" class="form-field ai-model-default-level">
                    <span>Default Level</span>
                    <ReasoningLevelSelect
                      v-model="model.defaultReasoningLevel"
                      :levels="model.reasoningLevels"
                      :inherited-level="null"
                      inherited-from=""
                      :test-id="`ai-model-default-level-${index}`"
                    />
                  </label>
                  <p v-if="model.kind === 'chat'" class="muted ai-model-toggle-hint" :data-testid="`ai-model-default-level-hint-${index}`">
                    ProPR sends the default level to this model for a call that no review pass, purpose assignment,
                    logical model or baseline level chooses a level for. With Provider default, ProPR sends no level,
                    and the provider applies its own default.
                  </p>
                </div>
              </div>
            </div>
          </div>

          <div class="ai-subsection ai-purposes-hint">
            <p class="muted">
              Models are assigned to product purposes and review passes from the <strong>Purposes</strong> and
              <strong>Review passes</strong> sections — through named logical models, no longer per connection.
            </p>
          </div>

          <div v-if="editor.mode === 'edit' && selectedProfile" class="ai-subsection">
            <div class="ai-subsection-header">
              <div>
                <h5>Profile Actions</h5>
                <p class="muted">Verify, activate, or remove the selected profile without returning to the list.</p>
              </div>
            </div>

            <!-- The same reason and remedy as the list row, because a profile opened from a link is read here
                 and nowhere else. -->
            <div
              v-if="connectionAvailability(selectedProfile)"
              class="ai-unavailable-note"
              data-testid="ai-unavailable-note-detail"
            >
              <p class="ai-unavailable-reason">{{ unavailableReasonText(connectionAvailability(selectedProfile)) }}</p>
              <p class="ai-unavailable-remedy">{{ unavailableRemedyText(connectionAvailability(selectedProfile)) }}</p>
            </div>

            <div class="ai-profile-actions ai-profile-actions--detail">
              <button
                v-if="!connectionAvailability(selectedProfile)"
                class="btn-secondary btn-sm"
                :disabled="busyConnectionId === selectedProfile.id"
                data-testid="ai-verify-detail"
                @click="handleVerify(selectedProfile)"
              >
                Verify
              </button>
              <button
                v-if="!selectedProfile.isActive && !connectionAvailability(selectedProfile)"
                class="btn-secondary btn-sm"
                :disabled="busyConnectionId === selectedProfile.id"
                data-testid="ai-activate-detail"
                @click="handleActivate(selectedProfile)"
              >
                Activate
              </button>
              <button
                v-if="selectedProfile.isActive"
                class="btn-secondary btn-sm"
                :disabled="busyConnectionId === selectedProfile.id"
                data-testid="ai-deactivate-detail"
                @click="handleDeactivate(selectedProfile)"
              >
                Deactivate
              </button>
              <button
                class="btn-danger btn-sm"
                :disabled="busyConnectionId === selectedProfile.id"
                data-testid="ai-delete-detail"
                @click="confirmDelete(selectedProfile)"
              >
                Delete
              </button>
            </div>
          </div>

          <div class="form-actions ai-editor-actions">
            <button class="btn-primary" :disabled="saving" data-testid="ai-save-profile" @click="saveProfile">
              {{ saving ? 'Saving…' : editor.mode === 'edit' ? 'Save Profile' : 'Create Profile' }}
            </button>
            <button class="btn-secondary" :disabled="saving" @click="resetEditor">Reset</button>
          </div>
        </div>
      </div>
      </ModalDialog>

          </div>
        </section>

        <section v-show="subView === 'logical-models'" class="section-card ai-config-pane">
          <div class="section-card-body">
            <ClientLogicalModelsSection :client-id="clientId" :connections="profiles" />
          </div>
        </section>

        <section v-show="subView === 'purposes'" class="section-card ai-config-pane">
          <div class="section-card-body">
            <ClientPurposeRolesSection :client-id="clientId" />
          </div>
        </section>

        <section v-show="subView === 'passes'" class="section-card ai-config-pane">
          <div class="section-card-body">
            <div v-if="clientDetailVm" class="ai-review-passes-section">
              <ClientReviewPassesEditor
                :model-value="clientDetailVm.editedReviewPasses.value"
                :connections="profiles"
                :logical-models="effectiveLogicalModels"
                @update:model-value="onReviewPassesUpdate"
              />
              <div class="ai-review-passes-actions">
                <button
                  class="btn-primary btn-sm"
                  type="button"
                  data-testid="review-passes-save"
                  :disabled="!clientDetailVm.isReviewPassesButtonEnabled()"
                  @click="clientDetailVm.saveReviewPasses()"
                >
                  Save review passes
                </button>
                <span v-if="clientDetailVm.reviewPassesSaveError.value" class="error">{{ clientDetailVm.reviewPassesSaveError.value }}</span>
              </div>
            </div>
            <p v-else class="muted">Review passes are configured from the client detail view.</p>
          </div>
        </section>

        <section v-show="subView === 'chat-models'" class="section-card ai-config-pane">
          <div class="section-card-body">
            <ClientChatModelsSection :client-id="clientId" :active="active && subView === 'chat-models'" />
          </div>
        </section>
    </div>

    <ModalDialog
      :isOpen="Boolean(actionRun)"
      :title="actionRun?.action.label ?? ''"
      @update:isOpen="closeDeclaredAction"
    >
      <div v-if="actionRun" class="ai-action-run" data-testid="ai-action-run">
        <!-- Shown before the run starts, so an operator whose deployment cannot meet the requirement reads it
             now and not when the run expires. -->
        <p
          v-if="actionRun.action.coLocationNotice"
          class="ai-action-notice"
          data-testid="ai-action-notice"
        >
          {{ actionRun.action.coLocationNotice }}
        </p>

        <p v-if="actionRun.error" class="error" data-testid="ai-action-error">{{ actionRun.error }}</p>

        <template v-if="actionRun.started">
          <p
            v-if="actionRun.result?.kind === 'completed'"
            class="ai-action-completed"
            data-testid="ai-action-completed"
          >
            {{ actionRun.result.message }}
          </p>
          <p
            v-else-if="actionRun.result?.kind === 'failed'"
            class="error"
            data-testid="ai-action-failed"
          >
            {{ actionRun.result.message }}
          </p>
          <p
            v-else-if="actionRun.result?.kind === 'openUrl'"
            class="ai-action-opened"
            data-testid="ai-action-opened"
          >
            The provider was opened in a new tab. Finish signing in there.
          </p>

          <p
            v-if="actionRun.invocation?.state === 'Pending'"
            class="ai-action-pending"
            data-testid="ai-action-pending"
          >
            {{ actionRun.invocation.waitingFor }}
          </p>
          <p
            v-else-if="actionRun.invocation?.state === 'Expired'"
            class="error"
            data-testid="ai-action-expired"
          >
            {{ actionRun.invocation.message }}
          </p>

          <!-- The form the family asked for, or the action's declared inputs once the operator has been sent
               to the provider. The second is the fallback for every flow. Shapes render as in the connection
               form: a choice is a select, a boolean is a checkbox. A text box for either would accept a value
               the family declared it will not take. -->
          <template v-if="actionFormFields.length > 0">
            <ProviderDeclaredFieldInput
              v-for="field in actionFormFields"
              :key="field.name ?? ''"
              v-model="actionRun.values[field.name!]"
              :field="field"
              :test-id="`ai-action-field-${field.name}`"
              :placeholder="field.placeholder ?? ''"
            />

            <button
              class="btn-primary btn-sm"
              :disabled="actionRun.busy"
              data-testid="ai-action-submit"
              @click="submitDeclaredActionValues"
            >
              Submit
            </button>
          </template>
        </template>

        <button
          v-else
          class="btn-primary btn-sm"
          :disabled="actionRun.busy"
          data-testid="ai-action-start"
          @click="startDeclaredAction"
        >
          Start
        </button>
      </div>
    </ModalDialog>

    <ConfirmDialog
      :open="Boolean(deleteTarget)"
      message="Delete this AI provider?"
      @confirm="deleteTarget && handleDelete(deleteTarget)"
      @cancel="deleteTarget = null"
    />
  </div>
</template>

<script setup lang="ts">
import { computed, inject, onMounted, ref, watch } from 'vue'
import ConfirmDialog from '@/components/dialogs/ConfirmDialog.vue'
import ModalDialog from '@/components/dialogs/ModalDialog.vue'
import ClientReviewPassesEditor from './ClientReviewPassesEditor.vue'
import ClientLogicalModelsSection from './ClientLogicalModelsSection.vue'
import ClientPurposeRolesSection from './ClientPurposeRolesSection.vue'
import { useChatOffered } from '@/features/chat/chatLicense'
import ClientChatModelsSection from './ClientChatModelsSection.vue'
import ModelCatalogPicker from './ModelCatalogPicker.vue'
import ProviderComputedFieldValue from './ProviderComputedFieldValue.vue'
import ProviderCredentialFieldInputs from './ProviderCredentialFieldInputs.vue'
import ProviderDeclaredFieldInput from './ProviderDeclaredFieldInput.vue'
import ReasoningLevelSelect from './ReasoningLevelSelect.vue'
import ReasoningLevelsField from './ReasoningLevelsField.vue'
import { listModels as listCatalogModels, listProviders as listCatalogProviders } from '@/services/modelCatalogService'

import { listEffectiveForClient, type LogicalModelResponse } from '@/services/logicalModelsService'
import { ClientDetailVmKey, type ReviewPassEntry } from '@/features/clients/view-models/useClientDetailViewModel'
import {
  applyCatalogEntryToModel,
  setReasoningLevels,
  unavailableReasonText,
  unavailableRemedyText,
  verificationChipClass,
  verificationLabel,
} from './aiConnectionsFormatters'
import { useClientAiConnectionsTab } from './useClientAiConnectionsTab'
import type { AiDeclaredFieldDto } from '@/services/aiConnectionsService'

const props = withDefaults(
  defineProps<{
    clientId: string
    // Whether the AI Providers tab is the active client tab. The subnavigation teleports into the client
    // sidebar only while active, so it never appears in another tab's sidebar.
    active?: boolean
  }>(),
  { active: false },
)

// exit: the user left the AI area via the subnav's back link, so the parent restores the client's own navigation.
// update:isDetailOpen: this tab owns the client sidebar while active (its subnav teleports into the shared target),
// the same upward signal the SCM-provider and webhook tabs emit — so the parent hides its default navigation without
// having to know which tab is active.
const emit = defineEmits<{ exit: []; 'update:isDetailOpen': [value: boolean] }>()

// Mirror the active state up as the sidebar-ownership signal (immediate so the initial state is correct on mount).
watch(() => props.active, (value) => emit('update:isDetailOpen', value), { immediate: true })

// The ordered review-pass list is owned by the shared client-detail view-model (persisted via the
// client PATCH). It is optional so this tab still mounts standalone; the editor renders only when the
// parent detail view provides the view-model.
const clientDetailVm = inject(ClientDetailVmKey, null)

// The AI configuration surface is split into a left subnavigation whose views follow the dependency
// pipeline: connections define credentials + models, logical models name roles over them, and purposes
// and passes consume those roles.
type AiConfigView = 'connections' | 'logical-models' | 'purposes' | 'passes' | 'chat-models'
const chatOffered = useChatOffered()
const subView = ref<AiConfigView>('connections')

const onReviewPassesUpdate = (passes: ReviewPassEntry[]) => {
  if (clientDetailVm) {
    clientDetailVm.editedReviewPasses.value = passes
  }
}

// The pass editor offers the client's logical models (its overrides plus the inherited tenant catalog) as the
// primary per-pass model source. Fetch them once for this client; a failure just leaves the picker empty, so
// every pass falls back to a raw connection + model.
const effectiveLogicalModels = ref<LogicalModelResponse[]>([])

const loadEffectiveLogicalModels = async () => {
  try {
    effectiveLogicalModels.value = await listEffectiveForClient(props.clientId)
  } catch {
    effectiveLogicalModels.value = []
  }
}

onMounted(loadEffectiveLogicalModels)
watch(() => props.clientId, loadEffectiveLogicalModels)

const {
  profiles,
  loading,
  discovering,
  saving,
  loadError,
  saveError,
  discoveryMessage,
  busyConnectionId,
  deleteTarget,
  viewMode,
  advancedSettingsOpen,
  editingModelId,
  editor,
  showListView,
  selectedProfile,
  availableProviderOptions,
  authModeOptions,
  providerLabel,
  authModeLabel,
  guidance,
  credentialFields,
  visibleDeclaredFields,
  computedDeclaredValues,
  storedDeclaredSecretNames,
  declaredFieldError,
  connectionAvailability,
  providersRestricted,
  actionRun,
  actionFormFields,
  isActionRunActive,
  declaredActionsFor,
  refreshProfiles,
  resetEditor,
  openCreateEditor,
  openEditEditor,
  goBackToList,
  handleProviderKindChange,
  addModel,
  removeModel,
  handleDiscoverModels,
  handleProbeConnection,
  probing,
  probeMessage,
  probeFailed,
  canProbe,
  saveProfile,
  handleVerify,
  handleActivate,
  handleDeactivate,
  confirmDelete,
  handleDelete,
  openDeclaredAction,
  startDeclaredAction,
  submitDeclaredActionValues,
  closeDeclaredAction,
} = useClientAiConnectionsTab(props)

// A stored secret is never returned, so its box starts empty; saying so beats an empty box that reads as
// unconfigured.
const declaredPlaceholder = (field: AiDeclaredFieldDto): string => {
  if (field.isSecret) {
    return storedDeclaredSecretNames.value.includes(field.name ?? '') ? 'Stored' : 'Paste the provider secret'
  }

  return field.placeholder ?? ''
}

// Said under a secret field that already holds a value, so the empty box does not read as unconfigured.
const storedSecretNote = (field: AiDeclaredFieldDto): string | null =>
  field.isSecret && storedDeclaredSecretNames.value.includes(field.name ?? '')
    ? 'A value is stored. Enter a new one to replace it.'
    : null
</script>

<style scoped>
/* The subnavigation is teleported into the client sidebar; give its back link the same spacing the
   SCM-provider detail uses so the swapped menu reads consistently. */
.ai-config-back {
  display: inline-flex;
  align-items: center;
  gap: 0.4rem;
  background: none;
  border: none;
  padding: 0;
  margin-bottom: 1.5rem;
  cursor: pointer;
  text-align: left;
  color: var(--color-text-muted);
}

.ai-connections-header {
  align-items: flex-start;
  gap: 1rem;
}

.ai-connections-subtitle {
  margin-top: 0.35rem;
  max-width: 56rem;
}

.ai-toolbar {
  display: flex;
  gap: 0.5rem;
  flex-wrap: wrap;
}

.ai-shell,
.ai-list-shell,
.ai-detail-shell {
  display: grid;
  gap: 1rem;
}

.ai-list-hint,
.ai-detail-nav-copy {
  margin: 0;
}

.ai-review-passes-section {
  display: grid;
  gap: 0.75rem;
}

.ai-review-passes-actions {
  display: flex;
  align-items: center;
  gap: 0.75rem;
}

.ai-detail-nav {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 0.75rem;
  flex-wrap: wrap;
}

.ai-profile-list {
  display: grid;
  gap: 0.85rem;
}

.ai-profile-card,
.ai-editor-card {
  border: 1px solid var(--color-border);
  border-radius: var(--radius-lg);
  background: var(--color-surface);
  padding: 1rem;
}

.ai-profile-card {
  cursor: pointer;
  transition: border-color 0.15s ease, box-shadow 0.15s ease, transform 0.15s ease;
}

.ai-profile-card:hover,
.ai-profile-card:focus-visible {
  border-color: var(--color-primary);
  box-shadow: 0 10px 26px rgba(15, 23, 42, 0.08);
  transform: translateY(-1px);
}

.ai-profile-card-header,
.ai-subsection-header,
.ai-model-row-header,
.ai-editor-header {
  display: flex;
  justify-content: space-between;
  gap: 0.75rem;
  align-items: flex-start;
}

.ai-profile-url {
  margin: 0.2rem 0 0;
  color: var(--color-text-muted);
  word-break: break-word;
}

.ai-chip-row {
  display: flex;
  gap: 0.4rem;
  flex-wrap: wrap;
  justify-content: flex-end;
}

.ai-profile-summary-grid {
  display: grid;
  grid-template-columns: 1fr 2.5fr;
  gap: 0.75rem;
  margin-top: 0.9rem;
}

.ai-model-tags {
  display: flex;
  flex-wrap: wrap;
  gap: 0.4rem;
  margin-top: 0.3rem;
}

.summary-label {
  display: block;
  font-size: 0.78rem;
  color: var(--color-text-muted);
}



.ai-verification-summary {
  margin: 0.9rem 0 0;
  color: var(--color-text-muted);
}

.ai-unavailable-note {
  margin-top: 0.9rem;
  padding: 0.6rem 0.75rem;
  border-radius: var(--radius-md);
  background: var(--color-danger-soft);
  border: 1px solid var(--color-danger);
}

.ai-unavailable-reason {
  margin: 0;
  font-weight: 600;
  font-size: 0.85rem;
}

.ai-unavailable-remedy {
  margin: 0.3rem 0 0;
  font-size: 0.82rem;
  color: var(--color-text-muted);
}

.ai-profile-actions,
.ai-editor-actions {
  display: flex;
  gap: 0.5rem;
  flex-wrap: wrap;
  margin-top: 1rem;
}

.ai-profile-actions--detail {
  margin-top: 0;
}

.ai-empty-state,
.ai-empty-inline {
  border: 1px dashed var(--color-border);
  border-radius: var(--radius-lg);
  padding: 1rem;
  display: grid;
  gap: 0.75rem;
  justify-items: start;
}

.ai-form-grid {
  display: grid;
  gap: 0.85rem;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  margin-top: 1rem;
}

.ai-form-grid-compact {
  grid-template-columns: repeat(3, minmax(0, 1fr));
}

.ai-form-grid-full {
  grid-column: 1 / -1;
}

.form-field {
  display: grid;
  gap: 0.4rem;
  /* Packed to the top of the cell. A field is a grid inside a grid row, so without this it stretches to the
     tallest field beside it and the extra height goes into its own rows — which makes a lone select taller than
     the input next to it whenever that input carries a hint under it. */
  align-content: start;
}

.form-field span {
  font-weight: 600;
}

/* Uniform inputs: drop the native number spinners so cost/token boxes match the text fields. */
.ai-form-grid input[type='number'] {
  appearance: textfield;
  -moz-appearance: textfield;
}

.ai-form-grid input[type='number']::-webkit-outer-spin-button,
.ai-form-grid input[type='number']::-webkit-inner-spin-button {
  appearance: none;
  -webkit-appearance: none;
  margin: 0;
}

.ai-model-toggles {
  display: flex;
  flex-wrap: wrap;
  gap: 1.25rem;
  margin-top: 1rem;
}

.checkbox-field {
  display: flex;
  align-items: center;
  gap: 0.55rem;
}

.checkbox-field span {
  font-weight: 500;
}

.ai-model-toggle-hint {
  margin: 0.5rem 0 0;
  font-size: 0.8rem;
}

.ai-model-reasoning-levels {
  margin-top: 1rem;
}

.ai-model-default-level {
  margin: 1rem 0 0;
  max-width: 24rem;
}

.ai-subsection {
  margin-top: 1.25rem;
  display: grid;
  gap: 0.9rem;
}

.ai-advanced-header {
  align-items: center;
}

.ai-model-row {
  border: 1px solid var(--color-border);
  border-radius: var(--radius-lg);
  padding: 0.9rem;
  display: grid;
  gap: 0.8rem;
}

.ai-discovery-message {
  margin-top: 0.75rem;
}

.ai-model-row-actions {
  display: flex;
  gap: 0.5rem;
  flex-wrap: wrap;
}

textarea {
  resize: vertical;
}

/* Checkbox group spacing */
.checkbox-group-field {
  display: flex;
  flex-direction: column;
}
.checkboxes-wrapper {
  display: flex;
  gap: 1.5rem;
  align-items: center;
  height: 100%;
}

/* Advanced settings details/summary */
.advanced-settings-details {
  border: 1px solid var(--color-border);
  border-radius: var(--radius-lg);
  background: rgba(255, 255, 255, 0.02);
}
.advanced-settings-summary {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 0.9rem 1.25rem;
  cursor: pointer;
  list-style: none;
}
.advanced-settings-summary::-webkit-details-marker {
  display: none;
}
.advanced-settings-summary .summary-content h5 {
  margin: 0 0 0.25rem 0;
}
.advanced-settings-summary .summary-content p {
  margin: 0;
}
.ai-advanced-settings-body {
  padding: 0 1.25rem 1.25rem 1.25rem;
  margin-top: 0.5rem;
}

/* Models compact list */
.compact-model-list {
  display: grid;
  gap: 0.5rem;
}
.model-summary-row {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 0.5rem;
}
.model-info {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  flex-wrap: wrap;
}
.model-display-name {
  font-size: 0.95rem;
}
.model-remote-id {
  font-family: monospace;
  font-size: 0.85rem;
}
.model-actions {
  display: flex;
  gap: 0.4rem;
}
.model-edit-form {
  display: flex;
  flex-direction: column;
  gap: 0.8rem;
  padding: 0.25rem;
}

.form-input-sm {
  padding: 0.35rem 0.5rem;
  font-size: 0.85rem;
  height: 34px;
}

@media (max-width: 720px) {
  .ai-form-grid,
  .ai-form-grid-compact {
    grid-template-columns: 1fr;
  }

  .ai-profile-summary-grid {
    grid-template-columns: 1fr;
  }

  .ai-detail-nav,
  .ai-subsection-header,
  .ai-model-row-header,
  .ai-editor-header,
  .ai-profile-card-header {
    flex-direction: column;
    align-items: stretch;
  }
}
</style>
