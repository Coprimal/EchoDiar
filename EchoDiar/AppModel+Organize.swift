import EchoAI
import EchoCore
import Foundation

/// Tags, folders and smart folders: `organizeStore` writes them, `organize` follows what it emits. Every action
/// changes the store only; the UI updates from the emitted snapshot. Failures are logged, never thrown.
extension AppModel {
    /// Launch: reads `tags.json` and `folders.json` on the store's actor (off the main thread), then follows its
    /// changes.
    func observeOrganize() {
        Task {
            // Subscribed first, so a change made between the first read and the loop is not missed.
            let changes = await organizeStore.changes()
            await organizeStore.load()
            organize = await organizeStore.snapshot
            for await next in changes { organize = next }
        }
    }

    /// The delete path, for conversations moved to the Trash as a whole: drops them from every tag and folder.
    func organizeConversationsDeleted(_ ids: Set<UUID>) async {
        guard !ids.isEmpty else { return }
        organizeQueue.waiting.removeAll { ids.contains($0.id) }
        do {
            try await organizeStore.removeConversations(ids)
        } catch {
            AppLog.error("organize", "could not remove deleted conversations: \(AppLog.describe(error))")
        }
    }

    // MARK: - Tags

    /// The new tag's id, with the next palette color; the existing tag's id when one has the name (ignoring case).
    /// Nil when the name is empty or the change could not be saved.
    @discardableResult
    func createTag(name: String, description: String = "") async -> UUID? {
        await changeOrganize("create a tag") { $0.tags.create(name: name, description: description)?.id } ?? nil
    }

    /// False when the name is empty, another tag has it, or the change could not be saved.
    @discardableResult
    func renameTag(_ id: UUID, to name: String) async -> Bool {
        await changeOrganize("rename tag \(id)") { $0.tags.rename(id, to: name) } ?? false
    }

    func setTagDescription(_ id: UUID, to description: String) {
        Task {
            await changeOrganize("set the description of tag \(id)") { $0.tags.setDescription(id, to: description) }
        }
    }

    func setTagColor(_ id: UUID, to color: String) {
        Task { await changeOrganize("set the color of tag \(id)") { $0.tags.setColor(id, to: color) } }
    }

    func deleteTag(_ id: UUID) {
        Task { await changeOrganize("delete tag \(id)") { $0.tags.delete(id) } }
    }

    /// Moves the source's meetings and its place in the smart folders and the library filter to the target, then
    /// deletes the source. The filter stays as it is when one of them is gone or the change could not be saved.
    func mergeTag(_ source: UUID, into target: UUID) {
        Task {
            let merged = await changeOrganize("merge tag \(source) into \(target)") {
                $0.mergeTag(source, into: target)
            }
            guard merged == true else { return }
            mergedTags = MergedTags(source: source, target: target)
        }
    }

    /// Gives the tag to the conversations; returns those skipped because they already have 5 tags. For a single
    /// conversation, a skip also sets `organizeNotice`.
    @discardableResult
    func assignTag(_ tagID: UUID, to conversationIDs: [UUID]) async -> [UUID] {
        let skipped = await changeOrganize("assign tag \(tagID)") { $0.tags.assign(tagID, to: conversationIDs) } ?? []
        if conversationIDs.count == 1, !skipped.isEmpty {
            organizeNotice = String(localized: "This meeting already has 5 tags.")
        }
        return skipped
    }

    func unassignTag(_ tagID: UUID, from conversationIDs: [UUID]) {
        Task { await changeOrganize("unassign tag \(tagID)") { $0.tags.unassign(tagID, from: conversationIDs) } }
    }

    // MARK: - Folders

    /// The new folder's id, at the top level (`parentID` nil) or as a subfolder. Nil when the name is empty, a sibling
    /// has it, the parent is unknown or already at the maximum depth, or the change could not be saved.
    @discardableResult
    func createFolder(name: String, parentID: UUID? = nil) async -> UUID? {
        await changeOrganize("create a folder") { $0.folders.create(name: name, parentID: parentID)?.id } ?? nil
    }

    /// False when the name is empty, a sibling has it, or the change could not be saved.
    @discardableResult
    func renameFolder(_ id: UUID, to name: String) async -> Bool {
        await changeOrganize("rename folder \(id)") { $0.folders.rename(id, to: name) } ?? false
    }

    func setFolderDescription(_ id: UUID, to description: String) {
        Task {
            await changeOrganize("set the description of folder \(id)") {
                $0.folders.setDescription(id, to: description)
            }
        }
    }

    /// Moves the folder under `parentID` (nil = top level). False when the move is not allowed (into itself or a
    /// subfolder, too deep, a sibling has its name) or could not be saved.
    @discardableResult
    func moveFolder(_ id: UUID, under parentID: UUID?) async -> Bool {
        await changeOrganize("move folder \(id)") { $0.folders.move(id, under: parentID) } ?? false
    }

    /// Its meetings become unfiled; its subfolders move up one level. The default folder setting is cleared when it was
    /// this folder (only this one: its subfolders stay).
    func deleteFolder(_ id: UUID) {
        Task {
            guard await changeOrganize("delete folder \(id)", { $0.folders.delete(id) }) != nil else { return }
            updateSettings { $0 = $0.clearingDefaultFolder(ifIn: [id]) }
        }
    }

    /// Files the meetings in the folder (out of any other one); nil unfiles them.
    func moveConversations(_ ids: [UUID], toFolder folderID: UUID?) {
        Task {
            await changeOrganize("move conversations to a folder") { $0.folders.moveConversations(ids, to: folderID) }
        }
    }

    /// A new meeting (a recording or an imported file) goes into the default folder, per
    /// `LibraryFolders.folderForNewMeeting`, decided on the store's current folders with the settings of now.
    func fileNewMeeting(_ id: UUID) {
        let settings = settings
        Task {
            await changeOrganize("file new meeting \(id)") { organize in
                guard let folderID = organize.folders.folderForNewMeeting(settings: settings) else { return }
                organize.folders.moveConversations([id], to: folderID)
            }
        }
    }

    // MARK: - Smart folders

    /// The new smart folder's id. Nil when the name is empty or the change could not be saved.
    @discardableResult
    func saveSmartFolder(name: String, filter: LibraryFilter) async -> UUID? {
        await changeOrganize("save a smart folder") {
            $0.folders.saveSmartFolder(name: name, filter: filter)?.id
        } ?? nil
    }

    /// False when the name is empty or the change could not be saved.
    @discardableResult
    func renameSmartFolder(_ id: UUID, to name: String) async -> Bool {
        await changeOrganize("rename smart folder \(id)") { $0.folders.renameSmartFolder(id, to: name) } ?? false
    }

    func updateSmartFolder(_ id: UUID, filter: LibraryFilter) {
        Task {
            await changeOrganize("update smart folder \(id)") { $0.folders.updateSmartFolder(id: id, filter: filter) }
        }
    }

    func deleteSmartFolder(_ id: UUID) {
        Task { await changeOrganize("delete smart folder \(id)") { $0.folders.deleteSmartFolder(id) } }
    }

    // MARK: - Organize with AI

    /// An organize run of one meeting, waiting in `organizeQueue` or running.
    struct OrganizeRequest {
        let id: UUID
        var parts: OrganizePart
        /// Asked for with "Organize with AI": its errors show, and the Organize toggles do not matter.
        var manual: Bool
        /// The meeting's folder when it was queued (nil = in no folder): the AI's folder is applied only while the
        /// meeting is still there.
        var folderAtQueue: UUID?
    }

    /// Organize runs, one at a time, first in, first out, at most one waiting per meeting.
    struct OrganizeQueue {
        var waiting: [OrganizeRequest] = []
        /// The run being prepared or running.
        var running: OrganizeRequest?
    }

    /// After a transcription: queues the parts the Organize settings turn on that the meeting still lacks (a title
    /// when neither the user nor the AI named it, tags when it has none, a folder when it is in none and one exists).
    /// Nothing without an Organize provider.
    func autoOrganize(_ id: UUID) {
        guard organizeProvider != nil,
              settings.organizeNamesMeetings || settings.organizeTagsMeetings || settings.organizeFilesMeetings
        else { return }
        Task {
            // The store's state, read from disk on first use, never the UI copy that may not be loaded yet.
            let snapshot = await organizeStore.snapshot
            guard let conversation = await library.conversations.first(where: { $0.id == id }),
                  conversation.hasTranscript else { return }
            let parts = automaticParts(of: conversation, in: snapshot)
            guard !parts.isEmpty else { return }
            enqueueOrganize(OrganizeRequest(
                id: id, parts: parts, manual: false, folderAtQueue: snapshot.folders.folderID(of: id)))
        }
    }

    /// "Organize with AI": queues `parts` for each meeting, whatever the Organize toggles, but never its Title for a
    /// meeting the user named. Nothing without an Organize provider.
    func organizeWithAI(ids: [UUID], parts: OrganizePart) {
        guard organizeProvider != nil, !parts.isEmpty else { return }
        Task {
            let snapshot = await organizeStore.snapshot
            let conversations = await library.conversations
            for id in ids {
                guard let conversation = conversations.first(where: { $0.id == id }), conversation.hasTranscript
                else { continue }
                var parts = parts
                if conversation.customTitle { parts.remove(.title) }
                guard !parts.isEmpty else { continue }
                enqueueOrganize(OrganizeRequest(
                    id: id, parts: parts, manual: true, folderAtQueue: snapshot.folders.folderID(of: id)))
            }
        }
    }

    /// Whether a queued or running organize run names meeting `id`, so the first summary does not.
    func organizeNamesSoon(_ id: UUID) -> Bool {
        ([organizeQueue.running].compactMap { $0 } + organizeQueue.waiting)
            .contains { $0.id == id && $0.parts.contains(.title) }
    }

    /// Starts the first waiting run whose meeting has no AI job, unless a run is under way; a run whose meeting has
    /// one goes to the end of the queue. One pass at most: when every meeting has a job, the next `endAIJob` calls
    /// this again.
    func pumpOrganizeQueue() {
        guard organizeQueue.running == nil else { return }
        for _ in organizeQueue.waiting.indices {
            let request = organizeQueue.waiting.removeFirst()
            guard aiJobs.entry(for: request.id) == nil else {
                organizeQueue.waiting.append(request)
                continue
            }
            organizeQueue.running = request
            Task { await runOrganize(request) }
            return
        }
    }

    /// Adds the run to the queue, its parts merged into the meeting's waiting run if there is one, then starts the next
    /// run if none is under way.
    private func enqueueOrganize(_ request: OrganizeRequest) {
        guard !deletingConversationIDs.contains(request.id) else { return }
        if let index = organizeQueue.waiting.firstIndex(where: { $0.id == request.id }) {
            organizeQueue.waiting[index].parts.formUnion(request.parts)
            organizeQueue.waiting[index].manual = organizeQueue.waiting[index].manual || request.manual
            if request.parts.contains(.folder) { organizeQueue.waiting[index].folderAtQueue = request.folderAtQueue }
        } else {
            organizeQueue.waiting.append(request)
        }
        pumpOrganizeQueue()
    }

    /// The parts an automatic run asks for, from the Organize toggles and the meeting's state.
    private func automaticParts(of conversation: Conversation, in snapshot: Organize) -> OrganizePart {
        var parts: OrganizePart = []
        if settings.organizeNamesMeetings, !conversation.customTitle, !conversation.aiTitled { parts.insert(.title) }
        if settings.organizeTagsMeetings, snapshot.tags.tagIDs(of: conversation.id).isEmpty { parts.insert(.tags) }
        if settings.organizeFilesMeetings, snapshot.folders.folderID(of: conversation.id) == nil,
           !snapshot.folders.folders.isEmpty {
            parts.insert(.folder)
        }
        return parts
    }

    /// Runs `request` (`organizeQueue.running`) as the meeting's AI job (`AIJobTable` kind `.title`, so a delete
    /// cancels it first), then frees the queue. Back to the end of the queue when a summary or question took the
    /// meeting's slot meanwhile.
    private func runOrganize(_ request: OrganizeRequest) async {
        let id = request.id
        let snapshot = await organizeStore.snapshot
        let conversation = await library.conversations.first { $0.id == id }
        guard let conversation, conversation.hasTranscript, !deletingConversationIDs.contains(id),
              let provider = organizeProvider else { return endOrganize() }
        var parts = request.parts
        if request.manual {
            if conversation.customTitle { parts.remove(.title) }
        } else {
            // The settings or the meeting may have changed while it waited.
            parts.formIntersection(automaticParts(of: conversation, in: snapshot))
        }
        let tagSlots = LibraryTags.maxTagsPerConversation - snapshot.tags.tagIDs(of: id).count
        let createsTags = settings.organizeCreatesTags
        // Without new tags and with none to pick, there is nothing to ask for.
        if tagSlots <= 0 || (!createsTags && snapshot.tags.tags.isEmpty) { parts.remove(.tags) }
        if snapshot.folders.folders.isEmpty { parts.remove(.folder) }
        guard !parts.isEmpty else { return endOrganize() }
        guard aiJobs.entry(for: id) == nil else {
            organizeQueue.running = nil
            enqueueOrganize(request)
            return
        }
        let client: (any LLMProvider)?
        do {
            client = try llmClient(for: provider)
        } catch {
            AppLog.error("ai", "could not organize conversation \(id): \(AppLog.describe(error))")
            if request.manual { aiError = (id, "\(provider.name): \(error.localizedDescription)") }
            return endOrganize()
        }
        guard let client else {
            AppLog.error("ai", "could not organize conversation \(id): \(provider.name) is not available")
            if request.manual { aiError = (id, String(localized: "\(provider.name) is not available.")) }
            return endOrganize()
        }
        let members = Set(conversations.map(\.id))
        let tags = snapshot.tags.tags
            .map { (tag: $0, uses: snapshot.tags.count(of: $0.id, among: members)) }
            .sorted { $0.uses != $1.uses ? $0.uses > $1.uses
                : $0.tag.name.localizedStandardCompare($1.tag.name) == .orderedAscending }
            .map { (name: $0.tag.name, description: $0.tag.description) }
        let folders = snapshot.folders.folders
            .compactMap { folder in
                snapshot.folders.path(of: folder.id).map { (id: folder.id, path: $0, description: folder.description) }
            }
            .sorted { $0.path.localizedStandardCompare($1.path) == .orderedAscending }
        let model = aiModel(for: provider, purpose: .organize)
        let language = settings.summaryLanguage
        let folder = conversation.folder
        let jobID = UUID()
        let task = Task { [weak self] in
            do {
                let transcript = try await Task.detached { try Transcript.read(from: folder) }.value
                // A delete during the read: no AI job is built (its `aiService.cancel` ran before it existed).
                try Task.checkCancellation()
                guard let self else { return }
                let answer = try await aiService.organize(
                    transcript: transcript, conversation: conversation, parts: parts, tagSlots: tagSlots,
                    existingTags: tags, folders: folders.map { (path: $0.path, description: $0.description) },
                    provider: client, model: model, language: language, jobID: jobID, createsTags: createsTags)
                if let answer {
                    let folderID = answer.folderPath.flatMap { path in folders.first { $0.path == path }?.id }
                    await applyOrganize(
                        answer, folderID: folderID, parts: parts, request: request, conversation: conversation)
                }
            } catch where !Task.isCancelled && self?.deletingConversationIDs.contains(id) != true {
                AppLog.error("ai", "could not organize conversation \(id): \(AppLog.describe(error))")
                if request.manual { self?.aiError = (id, error.localizedDescription) }
            } catch {}
            guard let self else { return }
            // Freed before the job ends: `endAIJob` starts the next run.
            organizeQueue.running = nil
            endAIJob(key: id)
        }
        aiJobs.start(
            key: id, kind: .title, usesInAppModel: provider.kind == .inApp,
            payload: AIJob(kind: .organize, jobID: jobID, task: task))
    }

    /// Frees the queue from a run that started no job, and starts the next one.
    private func endOrganize() {
        organizeQueue.running = nil
        pumpOrganizeQueue()
    }

    /// Applies what the AI gave for `parts`, each step only while the run is not cancelled and the meeting is not
    /// being deleted: the title (with the date first when `organizeTitleDate` is on; never over the user's), the tags
    /// (existing ones by name, new ones with the AI's description and the next palette color while
    /// `organizeCreatesTags` is on, up to 5), and the folder (`folderID`, the AI's pick; only while the meeting is
    /// still in the folder it was in when queued).
    private func applyOrganize(
        _ answer: OrganizeAnswer, folderID: UUID?, parts: OrganizePart, request: OrganizeRequest,
        conversation: Conversation
    ) async {
        let id = conversation.id
        func wanted() -> Bool { !Task.isCancelled && !deletingConversationIDs.contains(id) }
        if parts.contains(.title), var title = answer.title, wanted() {
            if settings.organizeTitleDate {
                let formatter = DateFormatter()
                formatter.locale = Locale(identifier: "en_US_POSIX")
                formatter.timeZone = .current
                formatter.dateFormat = "yyyy-MM-dd"
                title = formatter.string(from: conversation.createdAt) + " " + title
            }
            do {
                _ = try await library.applyAITitle(id: id, title: title)
            } catch {
                AppLog.error("ai", "could not title conversation \(id): \(AppLog.describe(error))")
                if request.manual { aiError = (id, error.localizedDescription) }
            }
        }
        if parts.contains(.tags), !answer.tags.isEmpty, wanted() {
            let (names, descriptions) = (answer.tags, answer.newTagDescriptions)
            // Read now: the user may have turned it off during the run.
            let createsTags = settings.organizeCreatesTags
            await changeOrganize("tag conversation \(id)") { organize in
                for name in names
                where organize.tags.tagIDs(of: id).count < LibraryTags.maxTagsPerConversation {
                    var tag = organize.tags.tag(named: name)
                    // No description: it was an existing tag, merged, renamed or deleted during the run.
                    if tag == nil, createsTags, let description = descriptions[name] {
                        tag = organize.tags.create(name: name, description: description)
                    }
                    if let tag { organize.tags.assign(tag.id, to: [id]) }
                }
            }
        }
        if parts.contains(.folder), let folderID, wanted() {
            let queuedIn = request.folderAtQueue
            await changeOrganize("file conversation \(id)") { organize in
                // The user filed it elsewhere meanwhile: their choice stays.
                guard organize.folders.folderID(of: id) == queuedIn else { return }
                organize.folders.moveConversations([id], to: folderID)
            }
        }
    }

    // MARK: - Store

    /// `change` applied and saved by the store; nil (logged) when it could not be saved.
    @discardableResult
    private func changeOrganize<T: Sendable>(
        _ action: String, _ change: @Sendable (inout Organize) throws -> T
    ) async -> T? {
        do {
            return try await organizeStore.mutate(change)
        } catch {
            AppLog.error("organize", "could not \(action): \(AppLog.describe(error))")
            return nil
        }
    }
}
