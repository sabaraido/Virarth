namespace Virarth.Print.PostScript;

/// <summary>PostScript's standard encodings, and glyph names to Unicode (for fonts the job did not send).</summary>
public static class Encodings
{
    static readonly string[] Ascii =
    [
        "space", "exclam", "quotedbl", "numbersign", "dollar", "percent", "ampersand", "quoteright", "parenleft", "parenright",
        "asterisk", "plus", "comma", "hyphen", "period", "slash", "zero", "one", "two", "three", "four", "five", "six", "seven",
        "eight", "nine", "colon", "semicolon", "less", "equal", "greater", "question", "at",
        "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z",
        "bracketleft", "backslash", "bracketright", "asciicircum", "underscore", "quoteleft",
        "a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l", "m", "n", "o", "p", "q", "r", "s", "t", "u", "v", "w", "x", "y", "z",
        "braceleft", "bar", "braceright", "asciitilde",
    ];

    static readonly (int code, string name)[] StdHigh =
    [
        (161, "exclamdown"), (162, "cent"), (163, "sterling"), (164, "fraction"), (165, "yen"), (166, "florin"), (167, "section"),
        (168, "currency"), (169, "quotesingle"), (170, "quotedblleft"), (171, "guillemotleft"), (172, "guilsinglleft"),
        (173, "guilsinglright"), (174, "fi"), (175, "fl"), (177, "endash"), (178, "dagger"), (179, "daggerdbl"),
        (180, "periodcentered"), (182, "paragraph"), (183, "bullet"), (184, "quotesinglbase"), (185, "quotedblbase"),
        (186, "quotedblright"), (187, "guillemotright"), (188, "ellipsis"), (189, "perthousand"), (191, "questiondown"),
        (193, "grave"), (194, "acute"), (195, "circumflex"), (196, "tilde"), (197, "macron"), (198, "breve"), (199, "dotaccent"),
        (200, "dieresis"), (202, "ring"), (203, "cedilla"), (205, "hungarumlaut"), (206, "ogonek"), (207, "caron"),
        (208, "emdash"), (225, "AE"), (227, "ordfeminine"), (232, "Lslash"), (233, "Oslash"), (234, "OE"), (235, "ordmasculine"),
        (241, "ae"), (245, "dotlessi"), (248, "lslash"), (249, "oslash"), (250, "oe"), (251, "germandbls"),
    ];

    static readonly string[] Latin1High =
    [
        // 144-159
        "dotlessi", "grave", "acute", "circumflex", "tilde", "macron", "breve", "dotaccent", "dieresis", ".notdef", "ring",
        "cedilla", ".notdef", "hungarumlaut", "ogonek", "caron",
        // 160-191
        "space", "exclamdown", "cent", "sterling", "currency", "yen", "brokenbar", "section", "dieresis", "copyright",
        "ordfeminine", "guillemotleft", "logicalnot", "hyphen", "registered", "macron", "degree", "plusminus", "twosuperior",
        "threesuperior", "acute", "mu", "paragraph", "periodcentered", "cedilla", "onesuperior", "ordmasculine",
        "guillemotright", "onequarter", "onehalf", "threequarters", "questiondown",
        // 192-255
        "Agrave", "Aacute", "Acircumflex", "Atilde", "Adieresis", "Aring", "AE", "Ccedilla", "Egrave", "Eacute", "Ecircumflex",
        "Edieresis", "Igrave", "Iacute", "Icircumflex", "Idieresis", "Eth", "Ntilde", "Ograve", "Oacute", "Ocircumflex",
        "Otilde", "Odieresis", "multiply", "Oslash", "Ugrave", "Uacute", "Ucircumflex", "Udieresis", "Yacute", "Thorn",
        "germandbls", "agrave", "aacute", "acircumflex", "atilde", "adieresis", "aring", "ae", "ccedilla", "egrave", "eacute",
        "ecircumflex", "edieresis", "igrave", "iacute", "icircumflex", "idieresis", "eth", "ntilde", "ograve", "oacute",
        "ocircumflex", "otilde", "odieresis", "divide", "oslash", "ugrave", "uacute", "ucircumflex", "udieresis", "yacute",
        "thorn", "ydieresis",
    ];

    public static PsArray Standard()
    {
        var a = NotDef();
        for (var i = 0; i < Ascii.Length; i++) a[32 + i] = PsName.Of(Ascii[i]);
        foreach (var (c, n) in StdHigh) a[c] = PsName.Of(n);
        return new PsArray(a);
    }

    public static PsArray IsoLatin1()
    {
        var a = NotDef();
        for (var i = 0; i < Ascii.Length; i++) a[32 + i] = PsName.Of(Ascii[i]);
        a[45] = PsName.Of("minus");
        for (var i = 0; i < Latin1High.Length; i++) a[144 + i] = PsName.Of(Latin1High[i]);
        return new PsArray(a);
    }

    static PsObj[] NotDef()
    {
        var a = new PsObj[256];
        Array.Fill(a, PsName.Of(".notdef"));
        return a;
    }

    static readonly Dictionary<string, int> ToUni = Build();

    static Dictionary<string, int> Build()
    {
        var d = new Dictionary<string, int>();
        for (var i = 0; i < Ascii.Length; i++) d[Ascii[i]] = 32 + i;
        for (var i = 16; i < Latin1High.Length; i++) d.TryAdd(Latin1High[i], 144 + i);
        foreach (var (n, u) in new (string, int)[]
        {
            ("space", 0x20), ("hyphen", 0x2D), ("quoteright", 0x2019), ("quoteleft", 0x2018), ("minus", 0x2212), ("fraction", 0x2044),
            ("florin", 0x192), ("quotesingle", 0x27), ("quotedblleft", 0x201C), ("guilsinglleft", 0x2039), ("guilsinglright", 0x203A),
            ("fi", 0xFB01), ("fl", 0xFB02), ("endash", 0x2013), ("dagger", 0x2020), ("daggerdbl", 0x2021), ("bullet", 0x2022),
            ("quotesinglbase", 0x201A), ("quotedblbase", 0x201E), ("quotedblright", 0x201D), ("ellipsis", 0x2026),
            ("perthousand", 0x2030), ("grave", 0x60), ("circumflex", 0x2C6), ("tilde", 0x2DC), ("breve", 0x2D8),
            ("dotaccent", 0x2D9), ("ring", 0x2DA), ("hungarumlaut", 0x2DD), ("ogonek", 0x2DB), ("caron", 0x2C7), ("emdash", 0x2014),
            ("Lslash", 0x141), ("lslash", 0x142), ("OE", 0x152), ("oe", 0x153), ("dotlessi", 0x131), ("Scaron", 0x160),
            ("scaron", 0x161), ("Zcaron", 0x17D), ("zcaron", 0x17E), ("Ydieresis", 0x178), ("trademark", 0x2122), ("Euro", 0x20AC),
            ("acute", 0xB4), ("dieresis", 0xA8), ("macron", 0xAF), ("cedilla", 0xB8), ("periodcentered", 0xB7), ("mu", 0xB5),
            ("asciicircum", 0x5E), ("asciitilde", 0x7E), ("nbspace", 0xA0), ("sfthyphen", 0xAD), ("middot", 0xB7),
        })
            d[n] = u;
        return d;
    }

    /// <summary>A glyph name's character: from the table, or a <c>uniXXXX</c> / <c>uXXXX</c> name.</summary>
    public static int Unicode(string name)
    {
        if (ToUni.TryGetValue(name, out var u)) return u;
        if (name.StartsWith("uni") && name.Length == 7 && int.TryParse(name.AsSpan(3), System.Globalization.NumberStyles.HexNumber, null, out u)) return u;
        if (name.StartsWith('u') && name.Length is 5 or 6 && int.TryParse(name.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out u)) return u;
        var dot = name.IndexOf('.');
        if (dot > 0) return Unicode(name[..dot]);
        return -1;
    }

    public static IEnumerable<string> KnownNames => ToUni.Keys;
}
