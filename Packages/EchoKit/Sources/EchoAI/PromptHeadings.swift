import Foundation

/// The languages the AI can be asked to write in, with the headings and words of the built-in summary templates and
/// the catch-up translated for some of them. The same table as the shared fixture
/// `windows/tests/EchoDiar.Tests/Fixtures/prompt-headings.json` (checked by `PromptBuilderTests`) and the Windows
/// `PromptHeadings.cs`.
public enum PromptHeadings {
    /// A language's names; `headings` and `words` are keyed by their exact English text (empty when not translated).
    struct Entry: Sendable {
        var englishName: String
        var autonym: String
        var headings: [String: String] = [:]
        var words: [String: String] = [:]
    }

    /// The words of the built-in templates that are translated, in the order the template rule lists them.
    static let wordKeys = ["None.", "unassigned", "Done:", "Next:", "Blockers:"]

    static let languages: [String: Entry] = [
        "en": Entry(englishName: "English", autonym: "English"),
        "fr": Entry(
            englishName: "French", autonym: "Français",
            headings: [
                "Overview": "Vue d'ensemble",
                "Conclusion": "Conclusion",
                "Key points": "Points clés",
                "Decisions": "Décisions",
                "Action items": "Actions à mener",
                "Open questions": "Questions en suspens",
                "Updates": "Avancement",
                "Feedback": "Retours",
                "Blockers and support needed": "Blocages et besoins d'aide",
                "Candidate overview": "Profil du candidat",
                "Strengths": "Points forts",
                "Concerns": "Réserves",
                "Notable answers": "Réponses marquantes",
                "Open questions for a follow-up": "Questions à approfondir",
                "Customer context": "Contexte client",
                "Needs and pain points": "Besoins et difficultés",
                "Objections": "Objections",
                "Budget and timeline": "Budget et calendrier",
                "Decision makers": "Décideurs",
                "Topic overview": "Présentation du sujet",
                "Key concepts": "Concepts clés",
                "Examples": "Exemples",
                "Questions raised": "Questions soulevées",
                "To review": "À réviser",
                "What happened": "Ce qui s'est passé",
                "Right now": "En ce moment",
                "New decisions / action items / open questions": "Nouvelles décisions / actions / questions en suspens",
            ],
            words: [
                "None.": "Aucune.",
                "unassigned": "non attribué",
                "Done:": "Fait :",
                "Next:": "Ensuite :",
                "Blockers:": "Blocages :",
            ]),
        "vi": Entry(
            englishName: "Vietnamese", autonym: "Tiếng Việt",
            headings: [
                "Overview": "Tổng quan",
                "Conclusion": "Kết luận",
                "Key points": "Điểm chính",
                "Decisions": "Quyết định",
                "Action items": "Việc cần làm",
                "Open questions": "Câu hỏi còn mở",
                "Updates": "Cập nhật",
                "Feedback": "Góp ý",
                "Blockers and support needed": "Vướng mắc và hỗ trợ cần thiết",
                "Candidate overview": "Tổng quan ứng viên",
                "Strengths": "Điểm mạnh",
                "Concerns": "Điểm cần lưu ý",
                "Notable answers": "Câu trả lời đáng chú ý",
                "Open questions for a follow-up": "Câu hỏi cần trao đổi thêm",
                "Customer context": "Bối cảnh khách hàng",
                "Needs and pain points": "Nhu cầu và khó khăn",
                "Objections": "Ý kiến phản đối",
                "Budget and timeline": "Ngân sách và thời gian",
                "Decision makers": "Người ra quyết định",
                "Topic overview": "Tổng quan chủ đề",
                "Key concepts": "Khái niệm chính",
                "Examples": "Ví dụ",
                "Questions raised": "Câu hỏi được nêu",
                "To review": "Cần ôn lại",
                "What happened": "Diễn biến",
                "Right now": "Hiện tại",
                "New decisions / action items / open questions": "Quyết định / việc cần làm / câu hỏi mới",
            ],
            words: [
                "None.": "Không có.",
                "unassigned": "chưa giao",
                "Done:": "Đã xong:",
                "Next:": "Tiếp theo:",
                "Blockers:": "Vướng mắc:",
            ]),
        "es": Entry(
            englishName: "Spanish", autonym: "Español",
            headings: [
                "Overview": "Resumen general",
                "Conclusion": "Conclusión",
                "Key points": "Puntos clave",
                "Decisions": "Decisiones",
                "Action items": "Tareas pendientes",
                "Open questions": "Preguntas abiertas",
                "Updates": "Novedades",
                "Feedback": "Comentarios",
                "Blockers and support needed": "Bloqueos y apoyo necesario",
                "Candidate overview": "Perfil del candidato",
                "Strengths": "Fortalezas",
                "Concerns": "Reservas",
                "Notable answers": "Respuestas destacadas",
                "Open questions for a follow-up": "Preguntas para un seguimiento",
                "Customer context": "Contexto del cliente",
                "Needs and pain points": "Necesidades y problemas",
                "Objections": "Objeciones",
                "Budget and timeline": "Presupuesto y plazos",
                "Decision makers": "Responsables de la decisión",
                "Topic overview": "Resumen del tema",
                "Key concepts": "Conceptos clave",
                "Examples": "Ejemplos",
                "Questions raised": "Preguntas planteadas",
                "To review": "Para repasar",
                "What happened": "Lo que ha pasado",
                "Right now": "Ahora mismo",
                "New decisions / action items / open questions": "Nuevas decisiones / tareas / preguntas abiertas",
            ],
            words: [
                "None.": "Ninguna.",
                "unassigned": "sin asignar",
                "Done:": "Hecho:",
                "Next:": "Siguiente:",
                "Blockers:": "Bloqueos:",
            ]),
        "de": Entry(englishName: "German", autonym: "Deutsch"),
        "it": Entry(englishName: "Italian", autonym: "Italiano"),
        "pt": Entry(englishName: "Portuguese", autonym: "Português"),
        "pt-BR": Entry(englishName: "Brazilian Portuguese", autonym: "Português do Brasil"),
        "nl": Entry(englishName: "Dutch", autonym: "Nederlands"),
        "sv": Entry(englishName: "Swedish", autonym: "Svenska"),
        "da": Entry(englishName: "Danish", autonym: "Dansk"),
        "nb": Entry(englishName: "Norwegian Bokmål", autonym: "Norsk bokmål"),
        "fi": Entry(englishName: "Finnish", autonym: "Suomi"),
        "pl": Entry(englishName: "Polish", autonym: "Polski"),
        "cs": Entry(englishName: "Czech", autonym: "Čeština"),
        "ro": Entry(englishName: "Romanian", autonym: "Română"),
        "hu": Entry(englishName: "Hungarian", autonym: "Magyar"),
        "el": Entry(englishName: "Greek", autonym: "Ελληνικά"),
        "tr": Entry(englishName: "Turkish", autonym: "Türkçe"),
        "ru": Entry(englishName: "Russian", autonym: "Русский"),
        "uk": Entry(englishName: "Ukrainian", autonym: "Українська"),
        "ar": Entry(englishName: "Arabic", autonym: "العربية"),
        "he": Entry(englishName: "Hebrew", autonym: "עברית"),
        "hi": Entry(englishName: "Hindi", autonym: "हिन्दी"),
        "id": Entry(englishName: "Indonesian", autonym: "Bahasa Indonesia"),
        "ms": Entry(englishName: "Malay", autonym: "Bahasa Melayu"),
        "th": Entry(englishName: "Thai", autonym: "ไทย"),
        "ja": Entry(englishName: "Japanese", autonym: "日本語"),
        "ko": Entry(englishName: "Korean", autonym: "한국어"),
        "zh-Hans": Entry(
            englishName: "Chinese, Simplified", autonym: "简体中文",
            headings: [
                "Overview": "概述",
                "Conclusion": "结论",
                "Key points": "要点",
                "Decisions": "决定",
                "Action items": "待办事项",
                "Open questions": "待解决问题",
                "Updates": "进展",
                "Feedback": "反馈",
                "Blockers and support needed": "障碍与所需支持",
                "Candidate overview": "候选人概况",
                "Strengths": "优势",
                "Concerns": "顾虑",
                "Notable answers": "值得注意的回答",
                "Open questions for a follow-up": "后续跟进问题",
                "Customer context": "客户背景",
                "Needs and pain points": "需求与痛点",
                "Objections": "异议",
                "Budget and timeline": "预算与时间表",
                "Decision makers": "决策者",
                "Topic overview": "主题概述",
                "Key concepts": "核心概念",
                "Examples": "示例",
                "Questions raised": "提出的问题",
                "To review": "待复习",
                "What happened": "会议经过",
                "Right now": "当前讨论",
                "New decisions / action items / open questions": "新的决定 / 待办事项 / 待解决问题",
            ],
            words: [
                "None.": "无。",
                "unassigned": "未指派",
                "Done:": "已完成：",
                "Next:": "下一步：",
                "Blockers:": "障碍：",
            ]),
        "zh-Hant": Entry(
            englishName: "Chinese, Traditional", autonym: "繁體中文",
            headings: [
                "Overview": "概述",
                "Conclusion": "結論",
                "Key points": "要點",
                "Decisions": "決定",
                "Action items": "待辦事項",
                "Open questions": "待解決問題",
                "Updates": "進展",
                "Feedback": "回饋",
                "Blockers and support needed": "障礙與所需支援",
                "Candidate overview": "候選人概況",
                "Strengths": "優勢",
                "Concerns": "顧慮",
                "Notable answers": "值得注意的回答",
                "Open questions for a follow-up": "後續追蹤問題",
                "Customer context": "客戶背景",
                "Needs and pain points": "需求與痛點",
                "Objections": "異議",
                "Budget and timeline": "預算與時程",
                "Decision makers": "決策者",
                "Topic overview": "主題概述",
                "Key concepts": "核心概念",
                "Examples": "範例",
                "Questions raised": "提出的問題",
                "To review": "待複習",
                "What happened": "會議經過",
                "Right now": "當前討論",
                "New decisions / action items / open questions": "新的決定 / 待辦事項 / 待解決問題",
            ],
            words: [
                "None.": "無。",
                "unassigned": "未指派",
                "Done:": "已完成：",
                "Next:": "下一步：",
                "Blockers:": "障礙：",
            ]),
    ]

    /// Codes that stand for a table language.
    static let aliases: [String: String] = [
        "zh": "zh-Hans",
        "zh-CN": "zh-Hans",
        "zh-SG": "zh-Hans",
        "zh-TW": "zh-Hant",
        "zh-HK": "zh-Hant",
        "zh-MO": "zh-Hant",
    ]

    /// The table key for `code`: `_` read as `-`, then the exact code (any case), an alias, the script subtag
    /// (Hans/Hant, as zh-Hans/zh-Hant), the primary subtag; nil when none matches.
    static func lookup(code: String) -> String? {
        let code = code.replacingOccurrences(of: "_", with: "-")
        if let key = key(code) { return key }
        let subtags = code.split(separator: "-").map(String.init)
        if subtags.count > 1 {
            switch subtags[1].lowercased() {
            case "hans": return "zh-Hans"
            case "hant": return "zh-Hant"
            default: break
            }
        }
        return subtags.first.flatMap(key)
    }

    /// The table key equal to `code` (any case), or its alias.
    private static func key(_ code: String) -> String? {
        let code = code.lowercased()
        return languages.keys.first { $0.lowercased() == code }
            ?? aliases.first { $0.key.lowercased() == code }?.value
    }

    private static func entry(_ code: String?) -> Entry? {
        code.flatMap(lookup).flatMap { languages[$0] }
    }

    /// `english` (a heading of the table) in `code`'s language; `english` itself when it has no translation.
    static func heading(_ english: String, for code: String?) -> String {
        entry(code)?.headings[english] ?? english
    }

    /// `english` (one of `wordKeys`) in `code`'s language; `english` itself when it has no translation.
    static func word(_ english: String, for code: String?) -> String {
        entry(code)?.words[english] ?? english
    }

    /// Whether `code`'s language has translated headings.
    static func translatesHeadings(_ code: String?) -> Bool {
        entry(code)?.headings.isEmpty == false
    }

    /// `"简体中文"` for `zh`; nil for a code not in the table.
    public static func autonym(for code: String) -> String? {
        entry(code)?.autonym
    }

    /// `"Chinese, Simplified"` for `zh`; nil for a code not in the table.
    public static func englishName(for code: String) -> String? {
        entry(code)?.englishName
    }
}
