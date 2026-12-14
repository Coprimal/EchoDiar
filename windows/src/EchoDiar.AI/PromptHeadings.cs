namespace EchoDiar.AI;

/// <summary>
/// The languages the AI can be asked to write in, with the headings and words of the built-in summary templates and the
/// catch-up translated for some of them (Swift <c>PromptHeadings</c>). The same table as the shared fixture
/// <c>tests/EchoDiar.Tests/Fixtures/prompt-headings.json</c> (checked by <c>PromptBuilderTests</c>).
/// </summary>
public static class PromptHeadings
{
    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();

    /// <summary>
    /// A language's names; <see cref="Headings"/> and <see cref="Words"/> are keyed by their exact English text (empty
    /// when not translated).
    /// </summary>
    internal sealed record Entry(string EnglishName, string Autonym)
    {
        public IReadOnlyDictionary<string, string> Headings { get; init; } = None;
        public IReadOnlyDictionary<string, string> Words { get; init; } = None;
    }

    /// <summary>The words of the built-in templates that are translated, in the order the template rule lists them.</summary>
    internal static readonly string[] WordKeys = ["None.", "unassigned", "Done:", "Next:", "Blockers:"];

    internal static readonly IReadOnlyDictionary<string, Entry> Languages = new Dictionary<string, Entry>(StringComparer.Ordinal)
    {
        ["en"] = new("English", "English"),
        ["fr"] = new("French", "Français")
        {
            Headings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Overview"] = "Vue d'ensemble",
                ["Conclusion"] = "Conclusion",
                ["Key points"] = "Points clés",
                ["Decisions"] = "Décisions",
                ["Action items"] = "Actions à mener",
                ["Open questions"] = "Questions en suspens",
                ["Updates"] = "Avancement",
                ["Feedback"] = "Retours",
                ["Blockers and support needed"] = "Blocages et besoins d'aide",
                ["Candidate overview"] = "Profil du candidat",
                ["Strengths"] = "Points forts",
                ["Concerns"] = "Réserves",
                ["Notable answers"] = "Réponses marquantes",
                ["Open questions for a follow-up"] = "Questions à approfondir",
                ["Customer context"] = "Contexte client",
                ["Needs and pain points"] = "Besoins et difficultés",
                ["Objections"] = "Objections",
                ["Budget and timeline"] = "Budget et calendrier",
                ["Decision makers"] = "Décideurs",
                ["Topic overview"] = "Présentation du sujet",
                ["Key concepts"] = "Concepts clés",
                ["Examples"] = "Exemples",
                ["Questions raised"] = "Questions soulevées",
                ["To review"] = "À réviser",
                ["What happened"] = "Ce qui s'est passé",
                ["Right now"] = "En ce moment",
                ["New decisions / action items / open questions"] = "Nouvelles décisions / actions / questions en suspens",
            },
            Words = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["None."] = "Aucune.",
                ["unassigned"] = "non attribué",
                ["Done:"] = "Fait :",
                ["Next:"] = "Ensuite :",
                ["Blockers:"] = "Blocages :",
            },
        },
        ["vi"] = new("Vietnamese", "Tiếng Việt")
        {
            Headings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Overview"] = "Tổng quan",
                ["Conclusion"] = "Kết luận",
                ["Key points"] = "Điểm chính",
                ["Decisions"] = "Quyết định",
                ["Action items"] = "Việc cần làm",
                ["Open questions"] = "Câu hỏi còn mở",
                ["Updates"] = "Cập nhật",
                ["Feedback"] = "Góp ý",
                ["Blockers and support needed"] = "Vướng mắc và hỗ trợ cần thiết",
                ["Candidate overview"] = "Tổng quan ứng viên",
                ["Strengths"] = "Điểm mạnh",
                ["Concerns"] = "Điểm cần lưu ý",
                ["Notable answers"] = "Câu trả lời đáng chú ý",
                ["Open questions for a follow-up"] = "Câu hỏi cần trao đổi thêm",
                ["Customer context"] = "Bối cảnh khách hàng",
                ["Needs and pain points"] = "Nhu cầu và khó khăn",
                ["Objections"] = "Ý kiến phản đối",
                ["Budget and timeline"] = "Ngân sách và thời gian",
                ["Decision makers"] = "Người ra quyết định",
                ["Topic overview"] = "Tổng quan chủ đề",
                ["Key concepts"] = "Khái niệm chính",
                ["Examples"] = "Ví dụ",
                ["Questions raised"] = "Câu hỏi được nêu",
                ["To review"] = "Cần ôn lại",
                ["What happened"] = "Diễn biến",
                ["Right now"] = "Hiện tại",
                ["New decisions / action items / open questions"] = "Quyết định / việc cần làm / câu hỏi mới",
            },
            Words = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["None."] = "Không có.",
                ["unassigned"] = "chưa giao",
                ["Done:"] = "Đã xong:",
                ["Next:"] = "Tiếp theo:",
                ["Blockers:"] = "Vướng mắc:",
            },
        },
        ["es"] = new("Spanish", "Español")
        {
            Headings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Overview"] = "Resumen general",
                ["Conclusion"] = "Conclusión",
                ["Key points"] = "Puntos clave",
                ["Decisions"] = "Decisiones",
                ["Action items"] = "Tareas pendientes",
                ["Open questions"] = "Preguntas abiertas",
                ["Updates"] = "Novedades",
                ["Feedback"] = "Comentarios",
                ["Blockers and support needed"] = "Bloqueos y apoyo necesario",
                ["Candidate overview"] = "Perfil del candidato",
                ["Strengths"] = "Fortalezas",
                ["Concerns"] = "Reservas",
                ["Notable answers"] = "Respuestas destacadas",
                ["Open questions for a follow-up"] = "Preguntas para un seguimiento",
                ["Customer context"] = "Contexto del cliente",
                ["Needs and pain points"] = "Necesidades y problemas",
                ["Objections"] = "Objeciones",
                ["Budget and timeline"] = "Presupuesto y plazos",
                ["Decision makers"] = "Responsables de la decisión",
                ["Topic overview"] = "Resumen del tema",
                ["Key concepts"] = "Conceptos clave",
                ["Examples"] = "Ejemplos",
                ["Questions raised"] = "Preguntas planteadas",
                ["To review"] = "Para repasar",
                ["What happened"] = "Lo que ha pasado",
                ["Right now"] = "Ahora mismo",
                ["New decisions / action items / open questions"] = "Nuevas decisiones / tareas / preguntas abiertas",
            },
            Words = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["None."] = "Ninguna.",
                ["unassigned"] = "sin asignar",
                ["Done:"] = "Hecho:",
                ["Next:"] = "Siguiente:",
                ["Blockers:"] = "Bloqueos:",
            },
        },
        ["de"] = new("German", "Deutsch"),
        ["it"] = new("Italian", "Italiano"),
        ["pt"] = new("Portuguese", "Português"),
        ["pt-BR"] = new("Brazilian Portuguese", "Português do Brasil"),
        ["nl"] = new("Dutch", "Nederlands"),
        ["sv"] = new("Swedish", "Svenska"),
        ["da"] = new("Danish", "Dansk"),
        ["nb"] = new("Norwegian Bokmål", "Norsk bokmål"),
        ["fi"] = new("Finnish", "Suomi"),
        ["pl"] = new("Polish", "Polski"),
        ["cs"] = new("Czech", "Čeština"),
        ["ro"] = new("Romanian", "Română"),
        ["hu"] = new("Hungarian", "Magyar"),
        ["el"] = new("Greek", "Ελληνικά"),
        ["tr"] = new("Turkish", "Türkçe"),
        ["ru"] = new("Russian", "Русский"),
        ["uk"] = new("Ukrainian", "Українська"),
        ["ar"] = new("Arabic", "العربية"),
        ["he"] = new("Hebrew", "עברית"),
        ["hi"] = new("Hindi", "हिन्दी"),
        ["id"] = new("Indonesian", "Bahasa Indonesia"),
        ["ms"] = new("Malay", "Bahasa Melayu"),
        ["th"] = new("Thai", "ไทย"),
        ["ja"] = new("Japanese", "日本語"),
        ["ko"] = new("Korean", "한국어"),
        ["zh-Hans"] = new("Chinese, Simplified", "简体中文")
        {
            Headings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Overview"] = "概述",
                ["Conclusion"] = "结论",
                ["Key points"] = "要点",
                ["Decisions"] = "决定",
                ["Action items"] = "待办事项",
                ["Open questions"] = "待解决问题",
                ["Updates"] = "进展",
                ["Feedback"] = "反馈",
                ["Blockers and support needed"] = "障碍与所需支持",
                ["Candidate overview"] = "候选人概况",
                ["Strengths"] = "优势",
                ["Concerns"] = "顾虑",
                ["Notable answers"] = "值得注意的回答",
                ["Open questions for a follow-up"] = "后续跟进问题",
                ["Customer context"] = "客户背景",
                ["Needs and pain points"] = "需求与痛点",
                ["Objections"] = "异议",
                ["Budget and timeline"] = "预算与时间表",
                ["Decision makers"] = "决策者",
                ["Topic overview"] = "主题概述",
                ["Key concepts"] = "核心概念",
                ["Examples"] = "示例",
                ["Questions raised"] = "提出的问题",
                ["To review"] = "待复习",
                ["What happened"] = "会议经过",
                ["Right now"] = "当前讨论",
                ["New decisions / action items / open questions"] = "新的决定 / 待办事项 / 待解决问题",
            },
            Words = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["None."] = "无。",
                ["unassigned"] = "未指派",
                ["Done:"] = "已完成：",
                ["Next:"] = "下一步：",
                ["Blockers:"] = "障碍：",
            },
        },
        ["zh-Hant"] = new("Chinese, Traditional", "繁體中文")
        {
            Headings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Overview"] = "概述",
                ["Conclusion"] = "結論",
                ["Key points"] = "要點",
                ["Decisions"] = "決定",
                ["Action items"] = "待辦事項",
                ["Open questions"] = "待解決問題",
                ["Updates"] = "進展",
                ["Feedback"] = "回饋",
                ["Blockers and support needed"] = "障礙與所需支援",
                ["Candidate overview"] = "候選人概況",
                ["Strengths"] = "優勢",
                ["Concerns"] = "顧慮",
                ["Notable answers"] = "值得注意的回答",
                ["Open questions for a follow-up"] = "後續追蹤問題",
                ["Customer context"] = "客戶背景",
                ["Needs and pain points"] = "需求與痛點",
                ["Objections"] = "異議",
                ["Budget and timeline"] = "預算與時程",
                ["Decision makers"] = "決策者",
                ["Topic overview"] = "主題概述",
                ["Key concepts"] = "核心概念",
                ["Examples"] = "範例",
                ["Questions raised"] = "提出的問題",
                ["To review"] = "待複習",
                ["What happened"] = "會議經過",
                ["Right now"] = "當前討論",
                ["New decisions / action items / open questions"] = "新的決定 / 待辦事項 / 待解決問題",
            },
            Words = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["None."] = "無。",
                ["unassigned"] = "未指派",
                ["Done:"] = "已完成：",
                ["Next:"] = "下一步：",
                ["Blockers:"] = "障礙：",
            },
        },
    };

    /// <summary>Codes that stand for a table language.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["zh"] = "zh-Hans",
        ["zh-CN"] = "zh-Hans",
        ["zh-SG"] = "zh-Hans",
        ["zh-TW"] = "zh-Hant",
        ["zh-HK"] = "zh-Hant",
        ["zh-MO"] = "zh-Hant",
    };

    /// <summary>
    /// The table key for <paramref name="code"/>: <c>_</c> read as <c>-</c>, then the exact code (any case), an alias,
    /// the script subtag (Hans/Hant, as zh-Hans/zh-Hant), the primary subtag; null when none matches.
    /// </summary>
    internal static string? Lookup(string code)
    {
        code = code.Replace('_', '-');
        if (Key(code) is { } key) return key;
        var subtags = code.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (subtags.Length > 1)
        {
            switch (subtags[1].ToLowerInvariant())
            {
                case "hans": return "zh-Hans";
                case "hant": return "zh-Hant";
            }
        }
        return subtags.Length > 0 ? Key(subtags[0]) : null;
    }

    /// <summary>The table key equal to <paramref name="code"/> (any case), or its alias.</summary>
    private static string? Key(string code)
    {
        code = code.ToLowerInvariant();
        return Languages.Keys.FirstOrDefault(k => k.ToLowerInvariant() == code)
            ?? Aliases.FirstOrDefault(a => a.Key.ToLowerInvariant() == code).Value;
    }

    private static Entry? EntryFor(string? code) =>
        code is not null && Lookup(code) is { } key ? Languages[key] : null;

    /// <summary><paramref name="english"/> (a heading of the table) in <paramref name="code"/>'s language; <paramref name="english"/> itself when it has no translation.</summary>
    internal static string Heading(string english, string? code) =>
        EntryFor(code)?.Headings.GetValueOrDefault(english) ?? english;

    /// <summary><paramref name="english"/> (one of <see cref="WordKeys"/>) in <paramref name="code"/>'s language; <paramref name="english"/> itself when it has no translation.</summary>
    internal static string Word(string english, string? code) =>
        EntryFor(code)?.Words.GetValueOrDefault(english) ?? english;

    /// <summary>Whether <paramref name="code"/>'s language has translated headings.</summary>
    internal static bool TranslatesHeadings(string? code) => EntryFor(code)?.Headings.Count > 0;

    /// <summary><c>"简体中文"</c> for <c>zh</c>; null for a code not in the table.</summary>
    public static string? Autonym(string code) => EntryFor(code)?.Autonym;

    /// <summary><c>"Chinese, Simplified"</c> for <c>zh</c>; null for a code not in the table.</summary>
    public static string? EnglishName(string code) => EntryFor(code)?.EnglishName;
}
