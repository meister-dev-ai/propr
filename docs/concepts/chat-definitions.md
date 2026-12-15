# Instructions, skills and agents

Administrators write three kinds of text for the [chat](chat.md):

| Kind | Purpose |
|---|---|
| Instruction | An instruction holds rules for every answer, for example "Name the owning team of every service." |
| Skill | A skill describes the procedure for one kind of request, for example the assessment of a database migration. It can have text files, such as a checklist. |
| Agent | An agent is a role with instructions of its own. It selects the groups of tools and the skills that the role can use, and it can name a preferred chat model. |

ProPR ships three skills of its own: "Explain the findings of ProPR", "Prepare a review" and "Triage the findings of
ProPR". They are available in every client without a setup. With the triage skill, the model checks each finding of the
newest review, including the withheld ones, against the code at the head commit, gives a verdict per finding and prepares
a reply, a thread status or a new comment when the user asks for one.

## Owner of a definition

A tenant administrator writes the definitions of a tenant, and they apply to all clients of the tenant. A client
administrator writes the definitions of a client, and they apply to that client. The System tenant has definitions as
well, so an installation without further tenants writes a shared rule once.

The skills that ProPR ships belong to no tenant. Administrators can read them and cannot change or delete them.

A client administrator reads the definitions of the tenant and cannot change them. The administrator can switch a skill
or an agent of the tenant, and a skill of ProPR, off for the client, for example a skill for a language that the client
does not use. The instructions of the tenant apply to every client.

The tenant page and the client page list the definitions in **Chat agents**.

## Use in the chat

ProPR adds the instructions of the tenant, then the instructions of the client in the order that the administrator set
and then the text of the selected agent to the rules that it gives the model. When two texts contradict each other, the model is told to follow the later one.
The rules of ProPR stay in force. They include that the chat posts nothing without an action of the user and that texts in
repositories and pull requests are data.

ProPR sends an instruction that is bound to repositories when the conversation is about a pull request of one of them.
In other conversations, the model sees the name of the instruction and its repositories, and it loads the text with a
tool before it explains code of such a repository.

The model sees the name and the description of each skill and loads the text of a skill when the request fits. A user can
also select a skill for one message. The skill then applies to that message, and later messages of the conversation see
its name.

A user selects an agent for a message. Without an agent, the chat has every tool and every skill that applies in the
client. With an agent, it has the tool groups and the skills of the agent. The model of a message is the model that the
user selects, and the reasoning level of the agent applies when that model is the preferred model of the agent.

Every user who can chat in a client can read the texts that apply there. A message keeps the versions that applied when
the user sent it, so a change during an answer takes effect with the next message. If an administrator deletes an
instruction before the answer starts, the answer does not use it.

The files `.meister-propr/instructions-*.md` in a repository belong to the
[reviews](reviews.md) and are no instructions for the chat. The chat can read them like every other file.

## Content of a definition

| Part | Rule |
|---|---|
| Name | The name is one line with at most 64 characters. It is unique among the definitions of the same kind and owner. |
| Description | The description has at most 1,024 characters. A skill needs one, because the model selects a skill by its description. |
| Text | The text has at most 100,000 characters. An agent can have an empty text. |
| Repositories | A client administrator can bind an instruction to repositories from the pull request list of the client. |
| Files | The model reads the files of a skill with a tool when the text of the skill refers to them. A skill can have text files of up to 1 MB each and 10 MB together. ProPR runs no file of a skill. |
| Agent settings | An agent lists its tool groups (pull requests, repositories, ProCursor sources, comments) and offers either all skills or the listed ones. The preferred model belongs to a connection of the tenant or, for an agent of a client, also to a connection of the client. The tools of the group for comments need the capability `pull-request-actions`. |

An agent narrows the tools of the chat. The [chat scope](chat.md#chat-scope-of-a-client) of the client and the role of
the user keep deciding which data the chat reads.

Keep secrets out of every part. ProPR stores the texts without encryption, as it does for prompt overrides, and the
model can repeat them in an answer.

Each instruction without repositories is part of every message, so a long one takes input tokens from each
conversation. The pages show the estimated tokens of a text and its share of the smallest context among the chat models
of the client, or among the models of the tenant connections that allow chat. ProPR estimates one token for four
characters.

## Import and export of skills

ProPR imports and exports skills in the format `SKILL.md`, which other AI tools also read. A skill in this format is a
folder with a file `SKILL.md`. The YAML fields at the start of this file hold the name and the description, the rest of
the file is the text, and the other files of the folder are the files of the skill.

An administrator imports a ZIP file, a folder or a single `SKILL.md` in the editor of a skill. The import fills the
editor and saves nothing, so the administrator reads the text and the files before the model follows them. ProPR leaves
out files that are not text, files larger than 1 MB and the YAML fields that it does not use, such as `license`, and the
editor lists them. An export does not contain these parts. ProPR refuses a skill whose text files are together larger
than 10 MB. Scripts of a skill stay text files, and ProPR runs none of them.

The editor exports each skill as a ZIP file, also a skill of the tenant and a skill of ProPR. The format allows only
lowercase letters, digits and hyphens in a name, so the export writes such a name and keeps the original one in the
field `metadata.title`. An import into ProPR restores the original name.

## Versions

ProPR saves each changed content as a new version and keeps the earlier ones. An administrator can read every version
and save its content again as the newest one. When two administrators edit the same definition, ProPR refuses the second
save and asks the administrator to load the definition again. The deletion of a definition deletes its versions.

ProPR records each creation, change and deletion, each change of the order, and each switch of a client in the audit
history of the tenant. The entries contain the name of the definition without its text, and the entry of a creation,
change or deletion also contains the version.

## License

Instructions and skills need the capability `ai-chat`. Agents need the capability `ai-tasks` in addition. Without a
capability, ProPR refuses to save the definitions that need it and keeps the stored ones. Without `ai-tasks`, the
console shows the section of the agents only while the tenant or the client has agents of its own, and an administrator
can read and delete them. ProPR refuses to copy the definitions of a client that has agents while `ai-tasks`
is missing.

The endpoints are listed under [instructions, skills and agents](../reference/api.md#instructions-skills-and-agents).
