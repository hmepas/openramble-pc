namespace DictationCore;

/// <summary>
/// Writes a spoken e-mail address or link the way it is written.
///
/// The recognizer already turns a spoken "dot" into a full stop inside a name:
/// it writes "john.smith", "billing.ts", "example.com". What stays spoken is
/// the "at" of an e-mail address and the "slash", "colon" and "underscore" of
/// a link or an address, so that is all this stage rewrites:
///
/// - "anna at gmail.com" becomes "anna@gmail.com", and "anna underscore lee
///   at gmail dot com" becomes "anna_lee@gmail.com". An address needs a
///   domain this stage can read, one that ends in a common top-level domain,
///   and a name before "at" that is one: a dot, an underscore or a digit in it
///   ("john.smith at example.com"), or a plain word after "to", "is", "email",
///   "cc" or the like in a sentence about mail ("Email maria at outlook.com").
///   "I bought it at amazon.com" and "Sign up at example.com" stay words.
/// - "github.com slash openramble slash releases" becomes
///   "github.com/openramble/releases", "localhost colon 3000 slash api"
///   becomes "localhost:3000/api", "http colon slash slash 192.168.1.20 colon
///   8000" becomes "http://192.168.1.20:8000", and "https colon slash slash
///   example.com" becomes "https://example.com".
///
/// A rule rewrites only the words of the form it matches, and never touches
/// text in backticks, a path or a command-line flag. File names need no rule:
/// the recognizer writes "billing.ts" itself. Every rule is English and
/// ASCII-only, so Russian text never matches one.
/// </summary>
internal static class WrittenForms
{
    internal static string Write(string text)
    {
        var pieces = new Pieces(text);
        bool addressed = pieces.WriteAddresses();
        bool linked = pieces.WriteLinks();
        return addressed || linked ? pieces.Rendered : text;
    }

    /// <summary>
    /// Top-level domains common enough to be dictated. Ones that are also
    /// file extensions ("md", "py", "sh", "rs", "zip", "mov") are left out.
    /// </summary>
    internal static readonly HashSet<string> TopLevelDomains =
    [
        "com", "org", "net", "edu", "gov", "mil", "int", "io", "co", "ai", "app", "dev", "me", "info", "biz",
        "xyz", "tech", "online", "site", "store", "cloud", "email", "school", "team", "studio", "design", "us",
        "uk", "ca", "de", "fr", "es", "it", "nl", "be", "ch", "at", "se", "no", "fi", "dk", "pl", "cz", "ru",
        "ua", "by", "kz", "il", "is", "ie", "eu", "jp", "cn", "kr", "in", "br", "au", "nz", "mx", "ar",
    ];

    /// <summary>Words that make a sentence one about mail: "Email maria at outlook.com".</summary>
    internal static readonly HashSet<string> MailWords =
    [
        "email", "e-mail", "emails", "emailed", "mail", "address", "cc", "bcc", "contact", "reach", "write",
        "send", "sent", "forward", "reply", "message", "ping",
    ];

    /// <summary>
    /// What can stand right before a plain name in an address: "to anna at",
    /// "is anna at", "cc anna at", "and anna at", "me at anna at".
    /// </summary>
    internal static readonly HashSet<string> AddressIntroducers =
    [
        "to", "is", "email", "e-mail", "mail", "cc", "bcc", "contact", "reach", "write", "ping", "message",
        "forward", "and", "or", "at",
    ];

    /// <summary>
    /// Plain words that are never the name in an address: "Send it to me at
    /// example.com" means where, not who.
    /// </summary>
    internal static readonly HashSet<string> NotNames =
    [
        "me", "us", "you", "him", "her", "them", "it", "this", "that", "the", "a", "an", "all", "everyone",
        "someone", "anyone", "here", "there", "home", "work", "up", "in", "out", "on", "off", "back", "now",
        "later", "once", "again", "least", "most",
    ];

    /// <summary>Spoken joiners inside an address: "anna underscore lee", "gmail dot com".</summary>
    internal static readonly Dictionary<string, string> Joiners = new()
    {
        ["underscore"] = "_",
        ["dot"] = ".",
    };

    internal static readonly HashSet<string> TrailingPunctuation = [",", ".", ";", ":", "!", "?", "…"];
    internal static readonly HashSet<string> SentenceEnding = [".", "!", "?", "…"];

    private static bool IsAsciiLetterOrDigit(char character) => char.IsAsciiLetterOrDigit(character);

    /// <summary>
    /// A domain: labels of letters, digits and hyphens joined by full stops,
    /// the last one a common top-level domain.
    /// </summary>
    internal static bool IsDomain(string text)
    {
        string[] labels = text.Split('.');
        if (labels.Length < 2 || !TopLevelDomains.Contains(labels[^1].ToLowerInvariant())) { return false; }
        return labels.All(static label =>
            label.Length != 0 && label[0] != '-' && label[^1] != '-'
            && label.All(static character => IsAsciiLetterOrDigit(character) || character == '-'));
    }

    /// <summary>An IPv4 address: "192.168.1.20".</summary>
    internal static bool IsAddress(string text)
    {
        string[] parts = text.Split('.');
        return parts.Length == 4 && parts.All(static part =>
            part.Length is >= 1 and <= 3 && part.All(char.IsAsciiDigit) && int.Parse(part) <= 255);
    }

    /// <summary>The name of an address as written: "anna", "john.smith", "tom123".</summary>
    internal static bool IsMailbox(string text)
    {
        if (text.Length == 0 || !IsAsciiLetterOrDigit(text[0]) || text[^1] == '.') { return false; }
        return text.Any(char.IsAsciiLetter)
            && text.All(static character => IsAsciiLetterOrDigit(character) || "._%+-".Contains(character));
    }

    /// <summary>One segment of a link's path: "openramble", "v1", "health-check".</summary>
    internal static bool IsSegment(string text) =>
        text.Length != 0 && text.All(static character => IsAsciiLetterOrDigit(character) || "._~-".Contains(character));

    /// <summary>
    /// One word with the whitespace in front of it. <see cref="Locked"/> marks a word
    /// inside backticks, a path or a flag, which no rule touches.
    /// </summary>
    private sealed class Piece
    {
        public Piece(string separator, string text, bool locked)
        {
            Separator = separator;
            Text = text;
            Locked = locked;
        }

        public string Separator { get; }

        public string Text { get; set; }

        public bool Locked { get; }

        /// <summary>The number of closing punctuation characters at the end of the word.</summary>
        private int TailLength
        {
            get
            {
                string[] characters = GraphemeText.Split(Text);
                int count = 0;
                while (count < characters.Length && TrailingPunctuation.Contains(characters[^(count + 1)])) { count += 1; }
                return string.Concat(characters[^count..]).Length;
            }
        }

        /// <summary>The word without its closing punctuation.</summary>
        public string Core => Text[..^TailLength];

        /// <summary>The closing punctuation alone.</summary>
        public string Tail => Text[^TailLength..];

        public string Word => Core.ToLowerInvariant();
    }

    private sealed class Pieces
    {
        private readonly List<Piece> items = [];
        private readonly string trailing;

        public Pieces(string text)
        {
            string[] characters = GraphemeText.Split(text);
            List<Range> locked = ProtectedSpanDetector.Detect(text)
                .Where(static span => span.Kind != ProtectedSpanKind.Identifier)
                .Select(static span => span.Range)
                .ToList();
            string separator = "";
            int index = 0;
            while (index < characters.Length)
            {
                if (CleanVerbatim.IsSpace(characters[index]))
                {
                    separator += characters[index];
                    index += 1;
                    continue;
                }

                int start = index;
                while (index < characters.Length && !CleanVerbatim.IsSpace(characters[index])) { index += 1; }
                int end = index;
                items.Add(new Piece(
                    separator,
                    string.Concat(characters[start..end]),
                    locked.Any(range => range.Start.Value < end && start < range.End.Value)));
                separator = "";
            }

            trailing = separator;
        }

        public string Rendered =>
            string.Concat(items.Select(static piece => piece.Separator + piece.Text)) + trailing;

        private bool Has(int index) => index >= 0 && index < items.Count;

        /// <summary>A free word with nothing closing it: one a rule may join.</summary>
        private bool IsBare(int index) => Has(index) && !items[index].Locked && items[index].Tail.Length == 0;

        /// <summary>Replace the words from <paramref name="start"/> to <paramref name="end"/> with <paramref name="text"/>.</summary>
        private void Replace(int start, int end, string text)
        {
            items[start].Text = text;
            items.RemoveRange(start + 1, end - start);
        }

        // MARK: E-mail addresses

        public bool WriteAddresses()
        {
            bool changed = false;
            int index = 1;
            while (index + 1 < items.Count)
            {
                if (Address(index) is not { } found)
                {
                    index += 1;
                    continue;
                }

                Replace(found.Start, found.End, found.Text + items[found.End].Tail);
                changed = true;
                index = found.Start + 1;
            }

            return changed;
        }

        /// <summary>
        /// The address whose "at" is the word at <paramref name="index"/>: where it starts,
        /// where it ends, and how it is written.
        /// </summary>
        private (int Start, int End, string Text)? Address(int index)
        {
            if (items[index].Word != "at" || !IsBare(index) || !IsBare(index - 1)
                || Domain(index + 1) is not { } found)
            {
                return null;
            }

            // The name, with any "underscore" or "dot" said inside it.
            string last = items[index - 1].Core;
            if (!IsMailbox(last) || Joiners.ContainsKey(last.ToLowerInvariant())) { return null; }
            int start = index - 1;
            string name = last;
            while (start >= 2 && IsBare(start - 1) && IsBare(start - 2)
                   && Joiners.TryGetValue(items[start - 1].Word, out string? joiner)
                   && IsMailbox(items[start - 2].Core) && !Joiners.ContainsKey(items[start - 2].Word))
            {
                name = items[start - 2].Core + joiner + name;
                start -= 2;
            }

            if (!name.Any(static character => character is '.' or '_' || char.IsAsciiDigit(character))
                && !IsNamedInMail(start))
            {
                return null;
            }

            return (start, found.End, name + "@" + found.Text);
        }

        /// <summary>
        /// A plain word as an address's name: after "to", "is", "cc" or a
        /// comma, in a sentence about mail, and no word like "me" or "it".
        /// </summary>
        private bool IsNamedInMail(int start)
        {
            if (start <= 0 || NotNames.Contains(items[start].Word)) { return false; }
            Piece before = items[start - 1];
            if (!AddressIntroducers.Contains(before.Word) && before.Tail != ",") { return false; }
            for (int at = start - 1; at >= 0; at -= 1)
            {
                if (at < start - 1 && GraphemeText.Split(items[at].Tail).Any(SentenceEnding.Contains)) { break; }
                if (MailWords.Contains(items[at].Word)) { return true; }
            }

            return false;
        }

        /// <summary>
        /// The domain starting at <paramref name="start"/>, as one word ("gmail.com") or said
        /// with "dot" ("gmail dot com"): where it ends and how it is written.
        /// </summary>
        private (int End, string Text)? Domain(int start)
        {
            if (!Has(start) || items[start].Locked) { return null; }
            int end = start;
            string domain = items[start].Core;
            (int End, string Text)? found = IsDomain(domain) ? (start, domain) : null;
            while (IsBare(end) && Has(end + 2) && items[end + 1].Word == "dot" && IsBare(end + 1)
                   && !items[end + 2].Locked)
            {
                domain += "." + items[end + 2].Core;
                end += 2;
                if (IsDomain(domain)) { found = (end, domain); }
            }

            return found;
        }

        // MARK: Links

        public bool WriteLinks()
        {
            bool changed = false;
            int index = 0;
            while (index < items.Count)
            {
                if (Link(index) is not { } found)
                {
                    index += 1;
                    continue;
                }

                Replace(found.Start, found.End, found.Text + items[found.End].Tail);
                changed = true;
                index = found.Start + 1;
            }

            return changed;
        }

        /// <summary>
        /// The link whose host is the word at <paramref name="index"/>, with a scheme said
        /// before it ("https colon slash slash"), a port ("colon 3000") or a
        /// path ("slash api slash health") said after it.
        /// </summary>
        private (int Start, int End, string Text)? Link(int index)
        {
            if (items[index].Locked) { return null; }
            // The host as one word, or said with "dot" ("example dot com"),
            // which counts only with a path, a port or a scheme around it:
            // "the dot com bubble" stays words.
            int hostEnd = index;
            string host = items[index].Core;
            if (!(IsDomain(host) || IsAddress(host) || host.ToLowerInvariant() == "localhost"))
            {
                if (Domain(index) is not { } found || found.End <= index) { return null; }
                (hostEnd, host) = (found.End, found.Text);
            }

            int start = index;
            string link = host;
            // "https colon slash slash example.com"
            if (index >= 4 && Enumerable.Range(index - 4, 4).All(IsBare)
                && items[index - 4].Word is "http" or "https" && items[index - 3].Word == "colon"
                && items[index - 2].Word == "slash" && items[index - 1].Word == "slash")
            {
                start = index - 4;
                link = items[index - 4].Word + "://" + host;
            }

            int end = hostEnd;
            if (IsBare(end) && IsBare(end + 1) && items[end + 1].Word == "colon" && Has(end + 2)
                && !items[end + 2].Locked && items[end + 2].Core.Length != 0
                && items[end + 2].Core.All(char.IsAsciiDigit))
            {
                link += ":" + items[end + 2].Core;
                end += 2;
            }

            while (IsBare(end) && IsBare(end + 1) && items[end + 1].Word == "slash" && Has(end + 2)
                   && !items[end + 2].Locked)
            {
                // "medium.com slash at waiwai": a handle.
                if (items[end + 2].Word == "at" && IsBare(end + 2) && Has(end + 3) && !items[end + 3].Locked
                    && IsSegment(items[end + 3].Core))
                {
                    link += "/@" + items[end + 3].Core;
                    end += 3;
                }
                else if (IsSegment(items[end + 2].Core))
                {
                    link += "/" + items[end + 2].Core;
                    end += 2;
                    // "payment underscore intents"
                    while (IsBare(end) && IsBare(end + 1) && items[end + 1].Word == "underscore" && Has(end + 2)
                           && !items[end + 2].Locked && IsSegment(items[end + 2].Core))
                    {
                        link += "_" + items[end + 2].Core;
                        end += 2;
                    }
                }
                else
                {
                    break;
                }
            }

            if (end <= hostEnd && start >= index) { return null; }
            return (start, end, link);
        }
    }
}
