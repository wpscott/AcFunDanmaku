using System;
using System.Collections.Generic;
using System.Collections.Generic;
using AcFunDanmu;

namespace AcFunDanmuConsole;

/// <summary>How much a private-message line reveals.</summary>
internal enum PmAnonymousLevel
{
    /// <summary>"someone sent a message": no sender, recipient or content.</summary>
    Someone = 0,

    /// <summary>"someone sent content": content only.</summary>
    ContentOnly = 1,

    /// <summary>"name sent a message": sender only.</summary>
    Sender = 2,

    /// <summary>"name sent a message to name": sender and recipient.</summary>
    Recipient = 3,

    /// <summary>"name sent content": sender and body.</summary>
    Content = 4,
}

/// <summary>
/// Anonymous output settings shared by the private-message and notification monitors.
/// </summary>
/// <remarks>
/// Private messages use one level; notifications switch anonymisation per category, so a caller can hide
/// comment senders while keeping gift senders visible.
/// </remarks>
internal sealed record AnonymousSettings(
    PmAnonymousLevel? PrivateMessages,
    IReadOnlySet<NotifyCategory> Categories)
{
    public const string Usage =
        "[--anonymous] [--anonymous-level someone|content-only|sender|to|content] " +
        "[--anonymous-category comment|like|at|gift|system|announcement|moment]";

    /// <summary>Reads the anonymous flags; an invalid value raises <see cref="ArgumentException"/>.</summary>
    public static AnonymousSettings Parse(string[] args)
    {
        PmAnonymousLevel? level = null;
        var categories = new HashSet<NotifyCategory>();

        if (args.Contains("--anonymous"))
        {
            level = PmAnonymousLevel.Someone;
            categories.UnionWith(Enum.GetValues<NotifyCategory>());
        }

        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];

            if (argument == "--anonymous-level")
            {
                if (index + 1 >= args.Length) throw new ArgumentException("--anonymous-level needs a value");

                level = ParseLevel(args[++index]);
            }
            else if (argument.StartsWith("--anonymous=", StringComparison.Ordinal))
            {
                AddCategories(categories, argument["--anonymous=".Length..]);
            }
            else if ((argument == "--anonymous-category" || argument == "--anonymous-categories") &&
                     index + 1 < args.Length)
            {
                AddCategories(categories, args[++index]);
            }
        }

        return new AnonymousSettings(level, categories);
    }

    /// <summary>Whether every notification category is anonymised.</summary>
    public bool AllCategories => Categories.Count == Enum.GetValues<NotifyCategory>().Length;

    private static PmAnonymousLevel ParseLevel(string value) => value.ToLowerInvariant() switch
    {
        "someone" => PmAnonymousLevel.Someone,
        "content-only" or "someone-content" => PmAnonymousLevel.ContentOnly,
        "sender" => PmAnonymousLevel.Sender,
        "recipient" or "to" => PmAnonymousLevel.Recipient,
        "content" or "full" => PmAnonymousLevel.Content,
        _ => throw new ArgumentException($"unknown anonymous level: {value}"),
    };

    private static void AddCategories(HashSet<NotifyCategory> categories, string value)
    {
        foreach (var name in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            categories.Add(ParseCategory(name));
        }
    }

    private static NotifyCategory ParseCategory(string name) => name.ToLowerInvariant() switch
    {
        "announcement" or "notice" => NotifyCategory.Announcement,
        "comment" => NotifyCategory.Comment,
        "like" => NotifyCategory.Like,
        "at" or "mention" => NotifyCategory.At,
        "gift" or "support" => NotifyCategory.Gift,
        "system" => NotifyCategory.System,
        "moment" or "reaction" or "dynamic" => NotifyCategory.MomentReaction,
        _ => throw new ArgumentException($"unknown notification category: {name}"),
    };
}
