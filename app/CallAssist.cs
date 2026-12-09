using System.Text;
using System.Text.RegularExpressions;

namespace RSPAudioRecorder;

/// <summary>
/// AI help for RSP Supply's sales agents, on the agent's own ChatGPT plan (ChatGptAccount):
///   Suggest       what to say or ask next during a call
///   Follow-up     a personal email after the call (Post Call's "Send email"), saved to Outlook Drafts
///                 or sent directly (OutlookAccount)
/// </summary>
public static class CallAssist
{
    private const int MaxTranscriptChars = 30000;

    private const string Company =
        "RSP Supply is an industrial supplier (design, fabrication and supply of industrial parts, controls and equipment).";

    private const string SuggestInstructions = Company + """

        You see the call transcript so far. Write what the agent should say next. Use casual tone, brevity,
        and permission to remove unnecessary details. The agent reads your text out loud, exactly as written,
        in the middle of the call. Use the agent's own voice, the way people talk on the phone.

        Never add a label or prefix (no "Say next:", "Suggestion:", "You could say"), quotation marks, bullets, notes, explanations or alternatives.
        Never use placeholders like [your name] or [customer]: use the names from the participants
        or the transcript, or leave the name out. If the transcript is empty or just starting, write a warm, natural opening.
        """;

    private const string EmailInstructions = Company + """

        Write the follow-up email an RSP Supply sales agent sends a customer right after a phone call,
        from the call transcript. It must sound like the agent dashed it off personally right after
        hanging up: casual, friendly and relaxed, like a quick note to someone they just had a good chat
        with.
        - Contractions and everyday words, short sentences. Nothing corporate or salesy ("I hope this
          email finds you well", "Thank you for your time today", "Please don't hesitate", "valued
          customer", "per our conversation", "as discussed").
        - No dashes or hyphens of any kind (no "-", "–" or "—"): use a comma, a period or a new sentence,
          and write words like "follow up" or "long term" without a hyphen. Part numbers, model numbers
          and phone numbers keep their exact characters.
        - No exclamation marks anywhere, also not in the greeting or sign off.
        - Spelled letters: write what the customer spelled, not the spelling words. The NATO alphabet
          (Alfa/Alpha, Bravo, Charlie, Delta, Echo, Foxtrot, Golf, Hotel, India, Juliett, Kilo, Lima, Mike,
          November, Oscar, Papa, Quebec, Romeo, Sierra, Tango, Uniform, Victor, Whiskey, X-ray, Yankee,
          Zulu), "B as in boy" and similar mean single letters; part numbers go together in capitals,
          for example "17 alpha omega GT 42" is 17AOGT42.
        - Follow the same flow as the conversation, in the same order. Mention the specific things you
          talked about, naturally including any personal detail the customer shared.
        - Recap what the agent promised and the next steps, with any dates or times that were agreed.
        - Use only facts from the call. Never invent prices, part numbers, stock, dates or promises.
        - Short: usually 50 to 140 words in two to four short paragraphs. No bullet lists unless the call
          listed several items.
        - Greet the customer by first name: "Hi <first name>," or "Hey <first name>,". Use the customer's
          first name given below, or the one said in the call. Only when neither is known: "Hi there,".
        - Sign off casually ("Thanks,", "Talk soon,", "Cheers,") with the agent's first name, then
          "RSP Supply" on the next line.
        Output exactly: a first line "Subject: <short, casual, specific subject>", a blank line, then the
        body.
        """;

    /// <summary>The transcript as "Name: text" lines in time order, the newest part if very long.</summary>
    /// <summary>The transcript as "Name: text" lines, one per turn, in time order (for Post Call).</summary>
    public static string PlainTranscript(Session s)
    {
        var sb = new StringBuilder();
        string? source = null;
        int speaker = 0;
        foreach (var seg in s.Segments.OrderBy(g => g.Start))
        {
            string text = DecodeSpelling(seg.Text.Trim());
            if (text.Length == 0) continue;
            int nextSpeaker = s.PcSpeaker(seg);
            if (seg.Source != source || nextSpeaker != speaker)
            {
                if (sb.Length > 0) sb.Append('\n');
                string label = nextSpeaker > 0 ? Session.PcSpeakerLabel(nextSpeaker) : s.LabelFor(seg.Source);
                if (label is "" or "Microphone") label = AppSettings.LastAgentName is { Length: > 0 } a ? a : "Agent";
                if (label == "PC audio") label = "Customer";
                sb.Append(label).Append(": ");
                source = seg.Source;
                speaker = nextSpeaker;
            }
            else sb.Append(' ');
            sb.Append(text);
        }
        return sb.ToString().Trim();
    }

    public static string TranscriptText(Session s, bool includePending, bool decodeSpelling = true, string? microphoneName = null)
    {
        string Label(string? source) => source == Sources.Mic && microphoneName != null ? microphoneName : s.LabelFor(source);
        var sb = new StringBuilder();
        string? source = null;
        int speaker = 0;
        foreach (var seg in s.Segments.OrderBy(g => g.Start))
        {
            int nextSpeaker = s.PcSpeaker(seg);
            if (seg.Source != source || nextSpeaker != speaker)
            {
                if (sb.Length > 0) sb.AppendLine();
                string label = nextSpeaker > 0 ? Session.PcSpeakerLabel(nextSpeaker) : Label(seg.Source);
                sb.Append('[').Append(Session.FormatTime(seg.Start)).Append("] ")
                  .Append(label.Length > 0 ? label : "Speaker").Append(": ");
                source = seg.Source;
                speaker = nextSpeaker;
            }
            string text = seg.Text.Trim();
            sb.Append(decodeSpelling ? DecodeSpelling(text) : text).Append(' ');
        }
        if (includePending && s.IsLive)
            foreach (var (src, text) in s.Partials.Where(p => p.Value.Length > 0))
                sb.AppendLine().Append("(speaking now) ").Append(Label(src) is { Length: > 0 } l ? l : "Speaker").Append(": ").Append(text);
        string all = sb.ToString().Trim();
        return all.Length > MaxTranscriptChars ? "…" + all[^MaxTranscriptChars..] : all;
    }

    private static string Participants(Session s)
    {
        string agent = s.LabelFor(Sources.Mic), customer = s.LabelFor(Sources.Pc);
        string detail = s.DetailFor(Sources.Pc);
        // A recording not started by a call: the agent is still whoever took this PC's last call.
        if (agent is "Microphone" or "") agent = AppSettings.LastAgentName;
        return $"Agent (RSP Supply): {(agent is "Microphone" or "" ? "the agent" : agent)}\n"
             + $"Customer: {(customer is "PC audio" or "" ? "the customer" : customer)}{(detail.Length > 0 && detail != customer ? $" ({detail})" : "")}";
    }

    public static async Task<string> SuggestAsync(Session s, Action<string> onDelta, CancellationToken ct)
    {
        string transcript = TranscriptText(s, includePending: true);
        string input = Participants(s) + "\n\nTranscript so far:\n" + (transcript.Length > 0 ? transcript : "(nothing said yet)");
        return CleanSuggestion(await ChatGptAccount.Instance.AskAsync(SuggestInstructions, input, onDelta, ct));
    }

    /// <summary>Just the words to say: no "Say next:"-style label and no wrapping quotes.</summary>
    public static string CleanSuggestion(string text)
    {
        string s = text.Trim();
        s = Regex.Replace(s, @"^\s*(\*\*)?(say next|say|next|suggestion|suggested reply|you could say|try saying|agent)(\*\*)?\s*[:：\-–—]\s*(\*\*)?", "", RegexOptions.IgnoreCase).Trim();
        if (s.Length >= 2 && "\"“'‘".Contains(s[0]) && "\"”'’".Contains(s[^1])) s = s[1..^1].Trim();
        return s;
    }

    // ------------------------------------------------------------------ email wording

    private static readonly string[] PhoneticWords =
    {
        "alfa", "alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel", "india", "juliet", "juliett",
        "kilo", "lima", "mike", "november", "oscar", "papa", "quebec", "romeo", "sierra", "tango", "uniform", "victor",
        "whiskey", "whisky", "x-ray", "xray", "yankee", "zulu", "omega",
    };

    private static readonly Dictionary<string, char> Phonetic = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alfa"] = 'A', ["alpha"] = 'A', ["bravo"] = 'B', ["charlie"] = 'C', ["delta"] = 'D', ["echo"] = 'E',
        ["foxtrot"] = 'F', ["golf"] = 'G', ["hotel"] = 'H', ["india"] = 'I', ["juliet"] = 'J', ["juliett"] = 'J',
        ["kilo"] = 'K', ["lima"] = 'L', ["mike"] = 'M', ["november"] = 'N', ["oscar"] = 'O', ["papa"] = 'P',
        ["quebec"] = 'Q', ["romeo"] = 'R', ["sierra"] = 'S', ["tango"] = 'T', ["uniform"] = 'U', ["victor"] = 'V',
        ["whiskey"] = 'W', ["whisky"] = 'W', ["x-ray"] = 'X', ["xray"] = 'X', ["yankee"] = 'Y', ["zulu"] = 'Z',
        ["omega"] = 'O',   // said for O, as in "17 alpha omega GT 42"
    };

    /// <summary>
    /// Phonetic spelling inside a code becomes letters: "17 alpha omega GT 42" -> "17AOGT42",
    /// "bravo seven alpha" -> "B7A". A lone word ("Mike said", "Oscar Mayer") is left alone: a run needs at
    /// least two phonetic words, or one next to a number or a short capital code.
    /// </summary>
    public static string DecodeSpelling(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var result = new StringBuilder();
        int last = 0;
        foreach (Match m in CodeRun.Matches(text))
        {
            var tokens = Regex.Split(m.Value, "[ ,]+").Where(t => t.Length > 0).ToList();
            int words = tokens.Count(t => Phonetic.ContainsKey(t));
            int others = tokens.Count - words;
            bool spelled = words > 0 && (words >= 2 || others >= 1);
            // A date ("November 12"), not spelling.
            if (spelled && tokens.Count == 2 && tokens[0].Equals("november", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(tokens[1], out int day) && day >= 1 && day <= 31) spelled = false;
            if (!spelled) continue;
            result.Append(text, last, m.Index - last);
            foreach (string t in tokens) result.Append(Phonetic.TryGetValue(t, out char letter) ? letter.ToString() : t.ToUpperInvariant());
            last = m.Index + m.Length;
        }
        if (last == 0) return text;
        result.Append(text, last, text.Length - last);
        return result.ToString();
    }

    // A stretch of code tokens: phonetic words, numbers, short capital codes (GT, A1), as whole words.
    private static readonly Regex CodeRun = new(
        @"\b(?:" + CodeToken() + @")(?:[ ,]+(?:" + CodeToken() + @"))+\b");

    private static string CodeToken() =>
        "(?i:" + string.Join("|", PhoneticWords.OrderByDescending(k => k.Length).Select(Regex.Escape)) + @")|\d+|[A-Z]{1,3}\d*";

    /// <summary>No exclamation marks and no dashes or hyphens (part numbers, phone numbers, emails keep theirs).</summary>
    public static string PolishEmailText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(line =>
        {
            string s = line;
            // A sign off like "Thanks!" becomes "Thanks,"; other exclamation marks become periods.
            s = Regex.Replace(s, @"^(\s*(?:thanks|thank you|cheers|talk soon|best|take care)(?: again)?)\s*!+\s*$", "$1,", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"!+", ".");
            // Dashes between words: " - ", "—", "–" become a comma.
            s = Regex.Replace(s, @"\s*[—–]\s*|\s+-\s+", ", ");
            // Hyphens inside words ("follow-up", "e-mail") become a space or nothing; not next to digits.
            s = Regex.Replace(s, @"\b[eE]-mail", m => m.Value[0] + "mail");
            s = Regex.Replace(s, @"(?<=[A-Za-z])-(?=[A-Za-z])", " ");
            // Tidy what that leaves.
            s = Regex.Replace(s, @"\s+,", ",");
            s = Regex.Replace(s, @",\s*([.,;:?])", "$1");
            s = Regex.Replace(s, @"\.{2,}", ".");
            s = Regex.Replace(s, @"\?\.", "?");
            s = Regex.Replace(s, @"^\s*,\s*", "");
            return s.TrimEnd();
        });
        return string.Join("\n", lines).Trim();
    }

    /// <summary>The NetSuite customer name without leading numbers/IDs or a company in parentheses.</summary>
    public static string CleanCustomerName(string name)
    {
        string s = Regex.Replace(name ?? "", @"\([^)]*\)", " ");
        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0 && Regex.IsMatch(words[0], @"^\d{4,}$")) words.RemoveAt(0);   // "61307 Jason DeFever"
        return string.Join(' ', words).Trim(' ', '-', ',', ':');
    }

    private static readonly HashSet<string> CompanyWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "inc", "llc", "ltd", "co", "corp", "corporation", "company", "supply", "supplies", "electric", "electrical",
        "services", "service", "industries", "industrial", "group", "systems", "solutions", "controls", "control",
        "automation", "engineering", "manufacturing", "mfg", "technologies", "technology", "tech", "enterprises",
        "international", "usa", "america", "the", "of", "and", "&", "plumbing", "power", "energy", "construction",
        "contractors", "equipment", "products", "partners", "associates", "holdings", "labs", "laboratories", "city",
        "county", "state", "university", "school", "district", "department", "dept", "hospital", "center", "works",
        "shop", "store", "distributors", "distribution", "sales", "parts", "motors", "machine", "machinery", "tool",
        "tools", "mechanical", "hvac", "instruments", "pumps", "fluid", "air", "water", "oil", "gas", "farms", "farm",
        "dynamics", "global", "national", "american", "pacific", "atlantic", "north", "south", "east", "west",
    };

    private static readonly HashSet<string> Titles = new(StringComparer.OrdinalIgnoreCase) { "mr", "mrs", "ms", "miss", "dr", "sir" };

    /// <summary>
    /// The customer's first name when their NetSuite name is a person's name ("61307 Jason DeFever" -> "Jason",
    /// "DeFever, Jason" -> "Jason"); "" for companies, numbers or anything unclear.
    /// </summary>
    public static string PersonFirstName(string name)
    {
        string clean = CleanCustomerName(name);
        if (clean.Length == 0 || Regex.IsMatch(clean, @"\d")) return "";
        if (clean.Count(c => c == ',') == 1)
        {
            var parts = clean.Split(',');
            clean = (parts[1].Trim() + " " + parts[0].Trim()).Trim();   // "Last, First"
        }
        var words = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 0 && Titles.Contains(words[0].TrimEnd('.'))) words.RemoveAt(0);
        if (words.Count < 2 || words.Count > 4) return "";
        if (words.Any(w => !Regex.IsMatch(w, @"^\p{L}[\p{L}'.\-]*$") || CompanyWords.Contains(w.Trim('.')))) return "";
        string first = words[0].Trim('.');
        if (first.Length < 2) return "";
        return first.All(c => !char.IsLetter(c) || char.IsUpper(c))
            ? char.ToUpperInvariant(first[0]) + first[1..].ToLowerInvariant()
            : first;
    }

    public sealed record EmailRequest(string To, string ToName, string CustomerName, string AgentName, string Transcript, string Participants,
        OutlookAccount.Relay? Relay = null);
    public sealed record EmailResult(string Mode, string Subject, string WebLink);

    /// <summary>The Outlook permission an email to <paramref name="to"/> needs (no address: a draft).</summary>
    public static string OutlookScopeFor(string to) =>
        AppSettings.EmailSendDirect && to.Trim().Length > 0 ? OutlookAccount.SendScope : OutlookAccount.DraftScope;

    /// <summary>Throws (needsSignIn) when ChatGPT or Outlook isn't connected for this email.</summary>
    public static void EnsureEmailAccounts(string to)
    {
        if (!ChatGptAccount.Instance.SignedIn)
            throw new AccountException("chatgpt", ChatGptAccount.SignInHint, needsSignIn: true);
        if (!OutlookAccount.Configured)
            throw new AccountException("outlook", "Outlook isn't set up in this build of RSP Supply Transcriber.");
        string scope = OutlookScopeFor(to);
        if (!OutlookAccount.Instance.Has(scope))
            throw new AccountException("outlook", scope == OutlookAccount.SendScope
                ? "Allow RSP Supply to send email from your Outlook (one time)."
                : "Connect your Outlook (one time), so the email can go to your Drafts.", needsSignIn: true);
    }

    /// <summary>Writes the follow-up email and saves it to Drafts (or sends it, per Settings).</summary>
    public static async Task<EmailResult> FollowUpEmailAsync(EmailRequest r, CancellationToken ct)
    {
        EnsureEmailAccounts(r.To);
        if (r.Transcript.Trim().Length < 40)
            throw new AccountException("email", "There's no transcript of this call to write from.");
        string firstName = PersonFirstName(r.CustomerName);
        string input = r.Participants
            + "\nCustomer's first name: " + (firstName.Length > 0 ? firstName : "not on file (use the one said in the call, if any)")
            + "\n\nCall transcript:\n" + r.Transcript;
        string text = await ChatGptAccount.Instance.AskAsync(EmailInstructions, input, null, ct, lowEffort: false);
        var (subject, body) = SplitSubject(text);
        subject = PolishEmailText(DecodeSpelling(subject));
        body = PolishEmailText(DecodeSpelling(body));
        if (body.Length == 0) throw new AccountException("email", "ChatGPT didn't write an email. Try again.");

        bool send = OutlookScopeFor(r.To) == OutlookAccount.SendScope;
        var outlook = OutlookAccount.Instance;
        if (send)
        {
            await outlook.SendAsync(r.To, r.ToName, subject, body, ct, r.Relay);
            return new EmailResult("sent", subject, "");
        }
        string link = await outlook.CreateDraftAsync(r.To, r.ToName, subject, body, ct, r.Relay);
        return new EmailResult("draft", subject, link);
    }

    internal static (string Subject, string Body) SplitSubject(string text)
    {
        var lines = text.Replace("\r\n", "\n").Trim().Split('\n').ToList();
        string subject = "Following up on our call";
        int i = lines.FindIndex(l => l.TrimStart().StartsWith("Subject:", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i < 3)
        {
            subject = lines[i].Trim()[8..].Trim().Trim('"', '*');
            lines.RemoveRange(0, i + 1);
        }
        string body = string.Join("\n", lines).Trim();
        return (subject.Length > 0 ? subject : "Following up on our call", body);
    }

    public static string ParticipantsFor(Session? s, string agent, string customer, string number)
    {
        if (s != null)
        {
            string fromSession = Participants(s);
            if (!fromSession.Contains("the agent") || agent.Length == 0) return fromSession;
        }
        return $"Agent (RSP Supply): {(agent.Length > 0 ? agent : "the agent")}\nCustomer: {(customer.Length > 0 ? customer : "the customer")}{(number.Length > 0 ? $" ({number})" : "")}";
    }
}
