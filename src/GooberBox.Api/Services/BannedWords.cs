namespace GooberBox.Api.Services;

// The profanity/slur list for TextModerationService. Terms are stored in the SAME canonical form the
// normalizer produces: lowercase, ASCII only, and no run of 3+ identical letters (legitimate double
// letters like the "ss" in "pussy" are kept). Edit this list to tune the filter — logic lives in
// TextModerationService. English-first by design; this is a deterrent, not an exhaustive policy.
internal static class BannedWords
{
    internal static readonly string[] Terms =
    [
        // profanity
        "fuck", "fucker", "motherfucker", "fuk", "fuckin", "fucking", "shit", "bullshit", "shithead",
        "bitch", "bastard", "asshole", "ass", "arse", "arsehole", "dick", "dickhead", "cock", "prick",
        "piss", "pissed", "bollocks", "wanker", "twat", "douche", "douchebag", "dumbass", "jackass",
        "goddamn",
        // explicit sexual
        "pussy", "cunt", "cum", "blowjob", "handjob", "dildo", "boner", "whore", "slut", "porn", "porno",
        "nude", "nudes", "jizz", "cumshot",
        // slurs (racial / ethnic / homophobic / ableist)
        "nigger", "nigga", "faggot", "fag", "retard", "retarded", "chink", "spic", "kike", "wetback",
        "tranny", "dyke", "coon", "gook",
        // explicit violent / abusive
        "rape", "rapist", "molest", "molester", "pedophile", "pedo",
    ];
}
