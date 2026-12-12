<!-- Copyright (c) Meister DEV UG (haftungsbeschränkt). -->
<!-- Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms. -->
<!-- This file implements commercial-only functionality. A commercial license is required to activate or use that functionality. -->

<template>
    <PageWithSidebar>
        <template #sidebar>
            <AppNavDrawer>
            <div id="provider-sidebar-target"></div>

            <div v-show="!isProviderDetailOpen && !isWebhookDetailOpen && !isAiDetailOpen" class="default-sidebar-content">
                <RouterLink class="back-link" :to="{ name: 'clients' }" style="margin-bottom: 0">
                    <i class="fi fi-rr-arrow-left"></i> Back to clients
                </RouterLink>

                <div v-if="!notFound && !loading && client" class="detail-page-title" style="margin-bottom: 1.5rem">
                    <h2 style="font-size: 1.25rem">{{ client.displayName }}</h2>
                    <p class="detail-page-subtitle">Client Configuration</p>
                </div>

                <PlatformAdminElevationPanel
                    v-if="isAdmin && client && tenantNeedsElevation(client.tenantId)"
                    compact
                    :tenant-id="client.tenantId ?? ''"
                    :tenant-name="client.tenantDisplayName"
                    :client-id="client.id"
                    :client-name="client.displayName"
                />

                <div v-if="!notFound && !loading && client" class="sidebar-nav">
                    <div v-if="canManageClient" class="sidebar-nav-group">
                        <h4>Configuration</h4>
                        <button class="sidebar-nav-link" :class="{ active: activeTab === 'config' }"
                            @click="activeTab = 'config'">
                            <i class="fi fi-rr-settings"></i> System
                        </button>
                        <button v-if="isCrawlConfigsAvailable" class="sidebar-nav-link"
                            :class="{ active: activeTab === 'crawl-configs' }" @click="activeTab = 'crawl-configs'">
                            <i class="fi fi-rr-spider"></i> Crawl Configs
                        </button>
                        <button class="sidebar-nav-link" :class="{ active: activeTab === 'mention-configs' }"
                            @click="activeTab = 'mention-configs'">
                            <i class="fi fi-rr-comment-question"></i> Mentions
                        </button>
                        <button class="sidebar-nav-link" :class="{ active: activeTab === 'webhooks' }"
                            @click="activeTab = 'webhooks'">
                            <i class="fi fi-rr-link-alt"></i> Webhooks
                        </button>
                        <button class="sidebar-nav-link" :class="{ active: activeTab === 'providers' }"
                            @click="activeTab = 'providers'">
                            <i class="fi fi-rr-plug-connection"></i> SCM Providers
                        </button>
                        <button v-if="isProCursorAvailable" class="sidebar-nav-link"
                            :class="{ active: activeTab === 'procursor' }" @click="activeTab = 'procursor'">
                            <i class="fi fi-rr-books"></i> ProCursor
                        </button>
                        <button class="sidebar-nav-link" :class="{ active: activeTab === 'ai' }"
                            @click="activeTab = 'ai'">
                            <i class="fi fi-rr-robot"></i> AI Providers
                        </button>
                        <button v-if="chatOffered" class="sidebar-nav-link" :class="{ active: activeTab === 'chat' }"
                            data-testid="client-nav-chat" @click="activeTab = 'chat'">
                            <i class="fi fi-rr-comments"></i> Chat
                        </button>
                        <button v-if="chatOffered" class="sidebar-nav-link" :class="{ active: activeTab === 'chat-agents' }"
                            data-testid="client-nav-chat-agents" @click="activeTab = 'chat-agents'">
                            <i class="fi fi-rr-comment-user"></i> Chat agents
                        </button>
                        <button v-if="isBudgetingAvailable" class="sidebar-nav-link"
                            :class="{ active: activeTab === 'budget' }" @click="activeTab = 'budget'">
                            <i class="fi fi-rr-badge-dollar"></i> Budget
                        </button>
                        <button v-if="isCodeInsightsAvailable" class="sidebar-nav-link"
                            :class="{ active: activeTab === 'code-insights' }"
                            @click="activeTab = 'code-insights'">
                            <i class="fi fi-rr-tags"></i> Code Insights
                        </button>
                    </div>

                    <div class="sidebar-nav-group">
                        <h4>{{ canManageClient ? "Reviews & Overrides" : "Reviews" }}</h4>
                        <button class="sidebar-nav-link" :class="{ active: activeTab === 'history' }"
                            @click="activeTab = 'history'">
                            <i class="fi fi-rr-time-past"></i> Review History
                        </button>
                        <button v-if="canManageClient" class="sidebar-nav-link"
                            :class="{ active: activeTab === 'dismissals' }"
                            @click="activeTab = 'dismissals'">
                            <i class="fi fi-rr-ban"></i> Dismissed Findings
                        </button>
                        <button v-if="canManageClient" class="sidebar-nav-link"
                            :class="{ active: activeTab === 'prompt-overrides' }"
                            @click="activeTab = 'prompt-overrides'">
                            <i class="fi fi-rr-code-simple"></i> Prompt Overrides
                        </button>
                    </div>

                    <div v-if="isUsageTabAvailable || (isBudgetingAvailable && canManageClient) || isCodeInsightsAvailable" class="sidebar-nav-group">
                        <h4>Analytics</h4>
                        <button v-if="isUsageTabAvailable" class="sidebar-nav-link" :class="{ active: activeTab === 'usage' }"
                            @click="activeTab = 'usage'">
                            <i class="fi fi-rr-chart-histogram"></i> Tokens & Usage
                        </button>
                        <button v-if="isBudgetingAvailable && canManageClient" class="sidebar-nav-link"
                            :class="{ active: activeTab === 'spend' }" @click="activeTab = 'spend'">
                            <i class="fi fi-rr-chart-line-up"></i> Spend &amp; Budget
                        </button>
                        <!-- Analytics, not settings: the Code Insights entry above configures collection, this
                             one reads what was collected. Any client user may see it: it judges the code, not
                             the reviewer. -->
                        <button v-if="isCodeInsightsAvailable" class="sidebar-nav-link"
                            :class="{ active: activeTab === 'code-quality' }" @click="activeTab = 'code-quality'">
                            <i class="fi fi-rr-chart-histogram"></i> Code Quality
                        </button>
                    </div>
                </div>
            </div>
            </AppNavDrawer>
        </template>

            <!-- A refresh must not take the page away once there is something on it. These states replace the
                 tabs only while nothing has loaded yet: every tab keeps its own state (which sub-section you are
                 on, a half-filled editor) in local component state, so unmounting them mid-session throws that
                 away and drops you back on the first sub-section of the tab you were working in. -->
            <p v-if="notFound" class="error" style="padding-top: 1rem">
                Client not found.
            </p>
            <p v-else-if="loadError && !client" class="error" style="padding-top: 1rem">
                Failed to load client. Please try again.
            </p>
            <p v-else-if="loading && !client" class="loading" style="padding-top: 1rem">
                Loading…
            </p>

            <template v-if="client && !notFound">
                <!-- A refresh that failed after the page was already up: reported without taking the work away. -->
                <p v-if="loadError" class="error" data-testid="client-refresh-error">
                    The client could not be refreshed, so what you see may be out of date.
                </p>

                <p v-if="copyConfigComplete" role="status">Configuration copied.</p>
                <CopyClientConfigurationDialog
                    v-if="canCopyConfiguration"
                    v-model:is-open="copyConfigOpen"
                    :client-id="client.id"
                    :client-name="client.displayName"
                    :tenant-name="client.tenantDisplayName"
                    :budget-available="isBudgetingAvailable"
                    :pro-cursor-available="isProCursorAvailable"
                    :code-insights-available="isCodeInsightsAvailable"
                    :chat-available="chatOffered"
                    @copied="refreshCopiedConfiguration"
                />

                <!-- Tab: Configuration -->
                <div v-if="canManageClient" v-show="activeTab === 'config'">
                    <ClientSystemTab>
                        <template #identity-actions>
                            <button v-if="canCopyConfiguration" type="button" class="btn-secondary"
                                aria-haspopup="dialog" @click="copyConfigOpen = true">
                                <i class="fi fi-rr-copy" aria-hidden="true"></i> Copy config from
                            </button>
                        </template>
                    </ClientSystemTab>
                </div>

                <div v-if="canManageClient" v-show="activeTab === 'crawl-configs'">
                    <ClientCrawlConfigsTab :clientId="client.id" />
                </div>

                <div v-if="canManageClient" v-show="activeTab === 'mention-configs'">
                    <ClientMentionConfigsTab :clientId="client.id" />
                </div>

                <div v-if="canManageClient" v-show="activeTab === 'webhooks'">
                    <ClientWebhookConfigsTab :clientId="client.id"
                        @update:isDetailOpen="isWebhookDetailOpen = $event" />
                </div>

                <div v-if="canManageClient" v-show="activeTab === 'providers'" class="provider-operations-tab">
                    <div v-if="providerUpgradeMessage" class="section-card provider-upgrade-note">
                        <div class="section-card-body">
                            <p class="muted">{{ providerUpgradeMessage }}</p>
                        </div>
                    </div>
                    <ClientProviderConnectionsTab :key="configurationVersions.scm" :clientId="client.id"
                        @update:isDetailOpen="isProviderDetailOpen = $event" />
                </div>

                <div v-if="canManageClient && isProCursorAvailable" v-show="activeTab === 'procursor'">
                    <ClientProCursorTab :key="configurationVersions.proCursor" :clientId="client.id" />
                </div>

                <!-- Tab: Usage -->
                <div v-if="isUsageTabAvailable" v-show="activeTab === 'usage'">
                    <UsageDashboard :clientId="client.id" />
                </div>

                <!-- Tab: Spend & Budget (FinOps). Content host mirrors the Budget tab: rendered for managers so a
                     deep link on an unlicensed install shows the upgrade note rather than a blank panel; the nav
                     entry stays hidden until Budgeting is licensed. -->
                <div v-if="canManageClient" v-show="activeTab === 'spend'">
                    <ClientSpendTab />
                </div>

                <!-- Tab: Review History -->
                <div v-show="activeTab === 'history'">
                    <ReviewHistorySection :clientId="client.id" />
                </div>

                <!-- Tab: Dismissed Findings -->
                <div v-if="canManageClient" v-show="activeTab === 'dismissals'">
                    <ClientDismissalsTab :client-id="client.id" />
                </div>

                <!-- Tab: Prompt Overrides -->
                <div v-if="canManageClient" v-show="activeTab === 'prompt-overrides'">
                    <ClientPromptOverridesTab :client-id="client.id" :active="activeTab === 'prompt-overrides'" />
                </div>

                <!-- Tab: AI Connections -->
                <div v-if="canManageClient" v-show="activeTab === 'ai'">
                    <ClientAiConnectionsTab :key="configurationVersions.ai" :client-id="client.id" :active="activeTab === 'ai'"
                        @update:isDetailOpen="isAiDetailOpen = $event" @exit="activeTab = 'config'" />
                </div>

                <!-- Tab: Chat. The scope of the chat; the chat models are a section of the AI Providers tab. -->
                <div v-if="canManageClient" v-show="activeTab === 'chat'">
                    <ClientChatTab :client-id="client.id" :active="activeTab === 'chat'" />
                </div>

                <!-- Tab: Chat agents. The instructions, skills and agents that the chat of the client uses. -->
                <div v-if="canManageClient" v-show="activeTab === 'chat-agents'">
                    <ClientChatAgentsTab :key="configurationVersions.aiDefinitions" :client-id="client.id" :active="activeTab === 'chat-agents'" />
                </div>

                <!-- Tab: Budget -->
                <div v-if="canManageClient" v-show="activeTab === 'budget'">
                    <ClientBudgetTab />
                </div>

                <!-- Tab: Code Insights. Content host mirrors the Budget tab: rendered for managers so a deep
                     link on an unlicensed install shows the upgrade note rather than a blank panel; the nav
                     entry stays hidden until Code Insights is licensed. -->
                <div v-if="canManageClient" v-show="activeTab === 'code-insights'" class="code-insights-tab">
                    <ClientCodeInsightsCollectionSection />
                    <ClientCodeInsightsTaxonomySection :key="configurationVersions.codeInsights" :client-id="client.id" />
                </div>

                <!-- Tab: Code Quality. The reading surface for what collection produced, pinned to this client.
                     Not gated on management: it says what the code keeps getting wrong, which is every
                     contributor's business. -->
                <div v-show="activeTab === 'code-quality'">
                    <ClientCodeQualityTab :client-id="client.id" />
                </div>
            </template>

        <TextViewerModal :isOpen="isTextViewerOpen" @update:isOpen="isTextViewerOpen = $event" :title="textViewerTitle"
            :text="textViewerContent" plain-text />
    </PageWithSidebar>
</template>

<script lang="ts" setup>
import { computed, provide, reactive, ref } from "vue";
import { RouterLink } from "vue-router";
import { AppNavDrawer, PageWithSidebar } from "@/components";
import CopyClientConfigurationDialog from "@/features/clients/components/CopyClientConfigurationDialog.vue";
import ClientSystemTab from "@/features/clients/components/ClientSystemTab.vue";
import ClientBudgetTab from "@/features/clients/components/ClientBudgetTab.vue";
import ClientCodeQualityTab from "@/features/clients/components/ClientCodeQualityTab.vue";
import ClientSpendTab from "@/features/clients/components/ClientSpendTab.vue";
import ClientCrawlConfigsTab from "@/features/clients/components/ClientCrawlConfigsTab.vue";
import ClientMentionConfigsTab from "@/features/clients/components/ClientMentionConfigsTab.vue";
import ClientWebhookConfigsTab from "@/features/clients/components/ClientWebhookConfigsTab.vue";
import ClientProviderConnectionsTab from "@/features/clients/components/ClientProviderConnectionsTab.vue";
import ClientAiConnectionsTab from "@/features/clients/components/ClientAiConnectionsTab.vue";
import ClientProCursorTab from "@/features/clients/components/ClientProCursorTab.vue";
import ClientChatAgentsTab from "@/features/clients/components/ClientChatAgentsTab.vue";
import ClientChatTab from "@/features/clients/components/ClientChatTab.vue";
import { useChatOffered } from "@/features/chat/chatLicense";
import { ClientChatSettingsKey, createClientChatSettings } from "@/features/chat/useClientChatSettings";
import ClientDismissalsTab from "@/features/clients/components/ClientDismissalsTab.vue";
import ClientPromptOverridesTab from "@/features/clients/components/ClientPromptOverridesTab.vue";
import ClientCodeInsightsTaxonomySection from "@/features/clients/components/ClientCodeInsightsTaxonomySection.vue";
import ClientCodeInsightsCollectionSection from "@/features/clients/components/ClientCodeInsightsCollectionSection.vue";
import UsageDashboard from "@/components/UsageDashboard.vue";
import ReviewHistorySection from "@/features/reviews/components/ReviewHistorySection.vue";
import TextViewerModal from "@/components/text/TextViewerModal.vue";
import PlatformAdminElevationPanel from "@/features/elevations/components/PlatformAdminElevationPanel.vue";
import { tenantNeedsElevation } from "@/composables/usePlatformAdminElevations";
import { RoleLevel } from "@/composables/roles";
import type { ClientConfigurationCopyRequest } from "@/services/clientConfigurationCopyService";
import { useSession } from "@/composables/useSession";
import { ClientDetailVmKey, useClientDetailViewModel } from "@/features/clients/view-models/useClientDetailViewModel";

const vm = useClientDetailViewModel();
const { isAdmin, hasTenantRole } = useSession();
// Shared with sub-tab components (e.g. ClientSystemTab) via inject.
provide(ClientDetailVmKey, vm);
// The Chat models section of the AI Providers tab and the Chat tab edit one settings object, because ProPR replaces the
// chat models and the chat scope together.
provide(ClientChatSettingsKey, createClientChatSettings(() => vm.client.value?.id ?? ""));
const {
    isProviderDetailOpen,
    isWebhookDetailOpen,
    isAiDetailOpen,
    client,
    loading,
    notFound,
    loadError,
    canManageClient,
    activeTab,
    providerUpgradeMessage,
    isCrawlConfigsAvailable,
    isBudgetingAvailable,
    isCodeInsightsAvailable,
    isUsageTabAvailable,
    isProCursorAvailable,
} = vm;

const chatOffered = useChatOffered();
const canCopyConfiguration = computed(() => canManageClient.value && (
    isAdmin?.value || (!!client.value?.tenantId && hasTenantRole(client.value.tenantId, RoleLevel.Administrator))
));
const copyConfigOpen = ref(false);
const copyConfigComplete = ref(false);
const configurationVersions = reactive({ scm: 0, ai: 0, proCursor: 0, codeInsights: 0, aiDefinitions: 0 });

function refreshCopiedConfiguration(selection: ClientConfigurationCopyRequest): void {
    copyConfigComplete.value = true;
    if (selection.scmConnections) configurationVersions.scm++;
    if (selection.aiConnections) configurationVersions.ai++;
    if (selection.proCursorSettings) configurationVersions.proCursor++;
    if (selection.codeInsightsSettings) configurationVersions.codeInsights++;
    if (selection.aiDefinitions) configurationVersions.aiDefinitions++;
    if (selection.clientSettings || selection.budgetSettings || selection.codeInsightsSettings) void vm.loadClient(selection);
}

// Text Viewer Modal
const isTextViewerOpen = ref(false);
const textViewerTitle = ref("");
const textViewerContent = ref("");
</script>

<style scoped>
.provider-operations-tab,
.code-insights-tab {
    display: flex;
    flex-direction: column;
    gap: 1rem;
}

.muted {
    color: var(--color-text-muted);
    font-style: italic;
    padding: 1rem 1.25rem;
}
</style>
