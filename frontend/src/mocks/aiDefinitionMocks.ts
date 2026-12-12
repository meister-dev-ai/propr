// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

// The instructions, skills and agents of the chat in the mock installation. The tenant has an instruction and a skill,
// and ProPR has its two skills; the pages of the tenant and of the clients can change them as with ProPR. The handlers
// check the license, the owner, the name and the version, and answer with the messages of ProPR.
//
// POST {base}/__mock/ai-definitions/agents-license?enabled=false stands for a license without `ai-tasks`.
// POST {base}/__mock/ai-definitions/change?name=… saves a new version of a definition as another administrator.

import { http, HttpResponse } from 'msw'

export const AI_TASKS_KEY = 'ai-tasks'

/** The message of a license that does not include agents, as ProPR words it. */
export const AGENTS_NOT_IN_LICENSE_MESSAGE = "This installation's license does not cover AI agents. A license that includes them is required."

/** The message of an installation without a license, as ProPR words it. */
export const AGENTS_COMMERCIAL_REQUIRED_MESSAGE =
  'A commercial license is required to define and use agents in the AI chat of ProPR, including in self-hosted deployments.'

const CHANGED = 'Another administrator changed this definition in the meantime. Load it again and repeat the change.'
const NOT_FOUND = 'The definition does not exist.'

type Kind = 'instruction' | 'skill' | 'agent'

interface Content {
  name: string
  description: string
  text: string
  repositories: unknown[]
  agent: Record<string, unknown> | null
  files: { path: string; text: string }[]
}

interface Version {
  version: number
  content: Content
  savedAt: string
  savedByName: string
}

interface Definition {
  id: string
  /** `tenant:{id}`, `client:{id}` or `builtIn`. */
  owner: string
  kind: Kind
  enabled: boolean
  versions: Version[]
}

interface State {
  definitions: Definition[]
  /** The definitions that are switched off for a client, as `clientId|definitionId`. */
  excluded: string[]
  agentsExcluded: boolean
}

export interface MockAiDefinitionSources {
  tenantIdOfClient: (clientId: string) => string | null
  /** The answer of a write that the license refuses for the capability, or null while it is available. */
  unlicensed: (capability: string) => Response | null
}

let sources: MockAiDefinitionSources = { tenantIdOfClient: () => null, unlicensed: () => null }

/** Registers the data of the mock installation. */
export function registerAiDefinitionMockSources(next: MockAiDefinitionSources): void {
  sources = next
}

const STATE_KEY = 'propr.mock.aiDefinitions'
let memory: State | null = null

function seed(id: string, owner: string, kind: Kind, content: Partial<Content>): Definition {
  return {
    id,
    owner,
    kind,
    enabled: true,
    versions: [{
      version: 1,
      content: { name: '', description: '', text: '', repositories: [], agent: null, files: [], ...content },
      savedAt: '2026-12-01T09:15:00Z',
      savedByName: 'admin',
    }],
  }
}

function initialState(): State {
  return {
    definitions: [
      seed('def-tone', 'tenant:tenant-1', 'instruction', {
        name: 'Tone',
        text: 'Answer in short sentences. Name the owning team of every service that the answer mentions.',
      }),
      seed('def-migration', 'tenant:tenant-1', 'skill', {
        name: 'Assess a database migration',
        description: 'Checks a migration for locks, missing indexes and a missing way back.',
        text: '1. Read every changed migration.\n2. Go through checklist.md for each statement.\n3. Report each risk with the path and the lines.',
        files: [{ path: 'checklist.md', text: '- Does the statement lock a large table?\n- Does a new foreign key have an index?\n- Can the change be reverted?' }],
      }),
      seed('def-explain', 'builtIn', 'skill', {
        name: 'Explain the findings of ProPR',
        description: 'Explains what the last ProPR review of a pull request reported, why each finding matters and whether it still applies.',
        text: '1. Find the pull request.\n2. Call get_propr_reviews and take the newest completed review.\n3. Explain each finding with its path and lines.',
      }),
      seed('def-prepare', 'builtIn', 'skill', {
        name: 'Prepare a review',
        description: 'Summarizes a pull request for a person who is about to review it: the purpose, the risky changes and the open threads.',
        text: '1. Find the pull request.\n2. Read the diffs of the files that change behavior.\n3. Answer with purpose, reading order, risks and open threads.',
      }),
    ],
    excluded: [],
    agentsExcluded: false,
  }
}

function readState(): State {
  try {
    const raw = globalThis.sessionStorage?.getItem(STATE_KEY)
    if (raw) return JSON.parse(raw) as State
  } catch {
    // The memory holds the state when the session storage refuses access.
  }

  return memory ?? initialState()
}

function change(update: (state: State) => void): void {
  const state = readState()
  update(state)
  memory = state
  try {
    globalThis.sessionStorage?.setItem(STATE_KEY, JSON.stringify(state))
  } catch {
    // The memory holds the state when the session storage refuses access.
  }
}

/** Puts the definitions back to those of a new mock session. */
export function resetAiDefinitionMockState(): void {
  memory = null
  try {
    globalThis.sessionStorage?.removeItem(STATE_KEY)
  } catch {
    // Nothing is stored when the session storage refuses access.
  }
}

/** Whether the license of the mock installation includes agents, which the switch decides. */
export function mockAgentsIncluded(): boolean {
  return !readState().agentsExcluded
}

interface Owner {
  key: string
  clientId: string | null
  tenantId: string | null
}

const tenantOwner = (tenantId: string): Owner => ({ key: `tenant:${tenantId}`, clientId: null, tenantId })
const clientOwner = (clientId: string): Owner => ({ key: `client:${clientId}`, clientId, tenantId: sources.tenantIdOfClient(clientId) })

function readable(owner: Owner, state: State): Definition[] {
  const tenant = `tenant:${owner.tenantId}`
  const kinds: Kind[] = ['instruction', 'skill', 'agent']
  return kinds.flatMap((kind) => [tenant, ...(owner.clientId ? [owner.key] : []), 'builtIn']
    .flatMap((key) => state.definitions.filter((definition) => definition.kind === kind && definition.owner === key)))
}

const newest = (definition: Definition): Version => definition.versions.at(-1)!
const tokens = (text: string): number => (text ? Math.max(1, Math.floor(text.length / 4)) : 0)

function summaryOf(owner: Owner, definition: Definition, state: State) {
  const { version, content, savedAt } = newest(definition)
  return {
    id: definition.id,
    owner: definition.owner.split(':')[0],
    kind: definition.kind,
    name: content.name,
    description: content.description,
    enabled: definition.enabled,
    available: !state.excluded.includes(`${owner.clientId}|${definition.id}`),
    version,
    estimatedTokens: tokens(content.text),
    fileCount: content.files.length,
    updatedAt: definition.owner === 'builtIn' ? null : savedAt,
    updatedByUserId: null,
  }
}

const refuse = (status: number, error: string, code: string | null = null) => HttpResponse.json({ error, code }, { status })

function answer(owner: Owner, id: string) {
  const state = readState()
  const definition = readable(owner, state).find((entry) => entry.id === id)
  return definition
    ? HttpResponse.json({ definition: summaryOf(owner, definition, state), content: newest(definition).content })
    : refuse(404, NOT_FOUND)
}

const listAnswer = (owner: Owner) => {
  const state = readState()
  return HttpResponse.json({ definitions: readable(owner, state).map((definition) => summaryOf(owner, definition, state)) })
}

function contentOf(body: any): Content {
  return {
    name: String(body?.name ?? '').trim(),
    description: String(body?.description ?? '').trim(),
    text: String(body?.text ?? ''),
    repositories: body?.repositories ?? [],
    agent: body?.agent ?? null,
    files: body?.files ?? [],
  }
}

function contentError(owner: Owner, kind: Kind, content: Content, ownId: string | null) {
  if (content.name.length === 0 || content.name.length > 64) return refuse(400, 'name is one line with 1 to 64 characters.', 'invalid_definition')
  if (kind === 'agent' && content.name.toLowerCase() === 'general') {
    return refuse(400, "'General' is the name of the built-in agent. Choose another name.", 'invalid_definition')
  }
  if (kind === 'skill' && !content.description) {
    return refuse(400, 'A skill needs a description, because the model selects a skill by its description.', 'invalid_definition')
  }
  if (kind !== 'agent' && !content.text.trim()) return refuse(400, 'text is required.', 'invalid_definition')
  if (content.files.some((file) => file.path.toLowerCase() === 'skill.md')) {
    return refuse(400, 'SKILL.md holds the text of the skill. Enter it as the text and not as a file.', 'invalid_definition')
  }
  const taken = readState().definitions.some((definition) =>
    definition.id !== ownId && definition.owner === owner.key && definition.kind === kind
    && newest(definition).content.name.toLowerCase() === content.name.toLowerCase())
  return taken
    ? refuse(400, `The name '${content.name}' is already in use by another ${kind} of the ${owner.clientId ? 'client' : 'tenant'}.`, 'definition_name_taken')
    : null
}

const unlicensed = (kind: Kind | undefined) =>
  sources.unlicensed('ai-chat') ?? (kind === 'agent' ? sources.unlicensed(AI_TASKS_KEY) : null)

function addVersion(definition: Definition, content: Content, savedByName: string): void {
  if (JSON.stringify(newest(definition).content) === JSON.stringify(content)) return
  definition.versions.push({ version: newest(definition).version + 1, content, savedAt: new Date().toISOString(), savedByName })
}

/** The definition of the owner for a change, or the refusal of ProPR for another one. */
function ownDefinition(owner: Owner, id: string): Definition | Response {
  const definition = readable(owner, readState()).find((entry) => entry.id === id)
  if (!definition) return refuse(404, NOT_FOUND)
  if (definition.owner === 'builtIn') return refuse(403, 'This skill comes with ProPR and cannot be changed or deleted.')
  return definition.owner === owner.key
    ? definition
    : refuse(403, 'This definition belongs to the tenant. A tenant administrator changes it.')
}

/** The definitions that apply in the client, as ProPR gives them to the chat. Without `ai-tasks`, it offers no agent. */
function applying(clientId: string, state: State): Definition[] {
  const agents = sources.unlicensed(AI_TASKS_KEY) === null
  return readable(clientOwner(clientId), state)
    .filter((definition) => definition.enabled && !state.excluded.includes(`${clientId}|${definition.id}`))
    .filter((definition) => definition.kind !== 'agent' || agents)
}

/** The instructions, skills and agents in the availability of the chat. */
export function mockAvailableDefinitions(clientId: string) {
  const listed = applying(clientId, readState())
  const of = (kind: Kind) => listed.filter((definition) => definition.kind === kind).map((definition) => {
    const { content } = newest(definition)
    return { content, shared: { id: definition.id, owner: definition.owner.split(':')[0], name: content.name } }
  })
  const skillIds = of('skill').map((entry) => entry.shared.id)
  return {
    instructions: of('instruction').map(({ content, shared }) => ({
      ...shared, repositories: content.repositories.map((repository) => (repository as { displayPath: string }).displayPath),
    })),
    skills: of('skill').map(({ content, shared }) => ({ ...shared, description: content.description })),
    agents: of('agent').map(({ content, shared }) => ({
      ...shared,
      description: content.description,
      configuredModelId: content.agent?.configuredModelId ?? null,
      reasoningLevel: content.agent?.reasoningLevel ?? null,
      skillIds: content.agent?.skillMode === 'selected' ? (content.agent.skillIds as string[]).filter((id) => skillIds.includes(id)) : null,
    })),
  }
}

/**
 * The reference to a selected definition as the message keeps it, or null when it does not apply in the client or the
 * selected agent does not offer the skill.
 */
export function mockMessageDefinition(clientId: string, kind: 'agent' | 'skill', id: string, agentId: string | null = null) {
  const agent = agentId && mockAvailableDefinitions(clientId).agents.find((entry) => entry.id === agentId)
  if (agent && agent.skillIds && !agent.skillIds.includes(id)) return null
  const definition = applying(clientId, readState()).find((entry) => entry.id === id && entry.kind === kind)
  return definition ? { id, version: newest(definition).version, name: newest(definition).content.name } : null
}

function ownerHandlers(path: string, ownerOf: (id: string) => Owner) {
  const owner = (params: Record<string, unknown>) => ownerOf(String(params.ownerId))
  return [
    http.get(path, ({ params }) => listAnswer(owner(params))),

    http.post(path, async ({ params, request }) => {
      const body = await request.json() as any
      const refused = unlicensed(body.kind)
      if (refused) return refused
      const content = contentOf(body.content)
      const error = contentError(owner(params), body.kind, content, null)
      if (error) return error
      const id = crypto.randomUUID()
      change((state) => state.definitions.push({
        id,
        owner: owner(params).key,
        kind: body.kind,
        enabled: body.enabled !== false,
        versions: [{ version: 1, content, savedAt: new Date().toISOString(), savedByName: 'admin' }],
      }))
      return answer(owner(params), id)
    }),

    http.put(`${path}/order`, async ({ params, request }) => {
      const body = await request.json() as { kind: Kind; definitionIds: string[] }
      const refused = unlicensed(undefined)
      if (refused) return refused
      const own = (definition: Definition) => definition.owner === owner(params).key && definition.kind === body.kind
      const stored = readState().definitions.filter(own).map((definition) => definition.id)
      if ([...stored].sort().join() !== [...body.definitionIds].sort().join()) {
        return refuse(409, 'The list does not contain exactly the stored definitions of this kind. Load the list again and repeat the change.', 'definition_changed')
      }
      change((state) => {
        const ordered = body.definitionIds.map((id) => state.definitions.find((definition) => definition.id === id)!)
        state.definitions = [...state.definitions.filter((definition) => !own(definition)), ...ordered]
      })
      return listAnswer(owner(params))
    }),

    http.get(`${path}/:definitionId`, ({ params }) => answer(owner(params), String(params.definitionId))),

    http.put(`${path}/:definitionId`, async ({ params, request }) => {
      const stored = ownDefinition(owner(params), String(params.definitionId))
      const refused = unlicensed(stored instanceof Response ? undefined : stored.kind)
      if (refused) return refused
      if (stored instanceof Response) return stored
      const body = await request.json() as any
      const content = contentOf(body.content)
      const error = contentError(owner(params), stored.kind, content, stored.id)
      if (error) return error
      if (body.version !== newest(stored).version) return refuse(409, CHANGED, 'definition_changed')
      change((state) => {
        const definition = state.definitions.find((entry) => entry.id === stored.id)!
        addVersion(definition, content, 'admin')
        definition.enabled = body.enabled ?? definition.enabled
      })
      return answer(owner(params), stored.id)
    }),

    http.delete(`${path}/:definitionId`, ({ params }) => {
      const refused = unlicensed(undefined)
      if (refused) return refused
      const stored = ownDefinition(owner(params), String(params.definitionId))
      if (stored instanceof Response) return stored
      change((state) => {
        state.definitions = state.definitions.filter((definition) => definition.id !== stored.id)
      })
      return new HttpResponse(null, { status: 204 })
    }),

    http.get(`${path}/:definitionId/versions`, ({ params }) => {
      const definition = readable(owner(params), readState()).find((entry) => entry.id === params.definitionId && entry.owner !== 'builtIn')
      if (!definition) return refuse(404, NOT_FOUND)
      return HttpResponse.json({
        versions: [...definition.versions].reverse().map((entry) => ({
          version: entry.version,
          name: entry.content.name,
          estimatedTokens: tokens(entry.content.text),
          savedAt: entry.savedAt,
          savedByUserId: null,
          savedByName: entry.savedByName,
        })),
      })
    }),

    http.get(`${path}/:definitionId/versions/:version`, ({ params }) => {
      const definition = readable(owner(params), readState()).find((entry) => entry.id === params.definitionId && entry.owner !== 'builtIn')
      const version = definition?.versions.find((entry) => entry.version === Number(params.version))
      return version ? HttpResponse.json(version.content) : refuse(404, NOT_FOUND)
    }),
  ]
}

/** The handlers of the definitions and of the switches of this mock. */
export function aiDefinitionHandlers(base: string) {
  return [
    http.post(`${base}/__mock/ai-definitions/agents-license`, ({ request }) => {
      const enabled = new URL(request.url).searchParams.get('enabled') !== 'false'
      change((state) => {
        state.agentsExcluded = !enabled
      })
      return HttpResponse.json({ enabled })
    }),

    http.post(`${base}/__mock/ai-definitions/change`, ({ request }) => {
      const name = new URL(request.url).searchParams.get('name')
      change((state) => {
        const definition = state.definitions.find((entry) => newest(entry).content.name === name)
        if (definition) addVersion(definition, { ...newest(definition).content, text: `${newest(definition).content.text}\nChanged by bob.` }, 'bob')
      })
      return HttpResponse.json({ changed: name })
    }),

    http.put(`${base}/clients/:clientId/ai-definitions/:definitionId/availability`, async ({ params, request }) => {
      const owner = clientOwner(String(params.clientId))
      const definition = readable(owner, readState()).find((entry) => entry.id === params.definitionId)
      const refused = unlicensed(undefined)
      if (refused) return refused
      if (!definition) return refuse(404, NOT_FOUND)
      if (definition.owner === owner.key) return refuse(400, 'This definition belongs to the client. Disable it instead.', 'invalid_definition')
      if (definition.kind === 'instruction') {
        return refuse(400, 'The instructions of the tenant apply to every client and cannot be switched off.', 'invalid_definition')
      }
      const { available } = await request.json() as { available: boolean }
      const key = `${owner.clientId}|${definition.id}`
      change((state) => {
        state.excluded = [...state.excluded.filter((entry) => entry !== key), ...(available ? [] : [key])]
      })
      return answer(owner, definition.id)
    }),

    http.get(`${base}/clients/:clientId/chat/definitions/:definitionId`, ({ params }) => {
      const clientId = String(params.clientId)
      return applying(clientId, readState()).some((definition) => definition.id === params.definitionId)
        ? answer(clientOwner(clientId), String(params.definitionId))
        : refuse(404, 'No such definition applies in this client.')
    }),

    ...ownerHandlers(`${base}/tenants/:ownerId/ai-definitions`, tenantOwner),
    ...ownerHandlers(`${base}/clients/:ownerId/ai-definitions`, clientOwner),
  ]
}
