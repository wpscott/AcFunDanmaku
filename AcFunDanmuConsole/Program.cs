using AcFunDanmu;
using AcFunDanmu.Enums;
using Google.Protobuf;
using ImcMessageType = AcFunDanmu.Im.Cloud.Message.ImcMessageType;
using CloudCustom = AcFunDanmu.Im.Cloud.Message.Custom;
using CloudText = AcFunDanmu.Im.Cloud.Message.Text;
using Microsoft.Extensions.Logging;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Timer = System.Timers.Timer;

namespace AcFunDanmuConsole;

internal partial class Program
{
    /// <summary>What the private-message mode should do for this run.</summary>
    private sealed record PmOptions(string ImagePath, long[] Targets, bool Stream, bool Backfill,
        PmAnonymousLevel? Anonymous);

    private static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
#if DEBUG
            .MinimumLevel.Debug()
#else
            .MinimumLevel.Information()
#endif
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .WriteTo.Debug()
            .CreateLogger();

        await Start(args);
    }

    private static Task Start(string[] args)
    {
        // Usage: AcFunDanmuConsole <userId> [im]     live danmaku, optionally with the private-message socket
        //        AcFunDanmuConsole --qr [png] [uid] sign in, then print the mailbox grouped by sender
        //        AcFunDanmuConsole --watch <roomId>  run the live, private-message and notification monitors together
        //        Anonymous flags apply to both modes; see AnonymousSettings.Usage.
        //        AcFunDanmuConsole --logout          delete the saved login
        if (args.Length > 0 && args[0] == "--logout") { LoginStore.Clear(); Log.Information("Saved login cleared"); return Task.CompletedTask; }

        if (args.Length > 0 && args[0] == "--watch")
        {
            if (args.Length < 2 || !long.TryParse(args[1], out var watchRoom))
            {
                Log.Error("Usage: AcFunDanmuConsole --watch <roomId> {Anonymous}", AnonymousSettings.Usage);
                return Task.CompletedTask;
            }

            AnonymousSettings settings;

            try
            {
                settings = AnonymousSettings.Parse(args);
            }
            catch (ArgumentException exception)
            {
                Log.Error(exception.Message);
                return Task.CompletedTask;
            }

            return RunWatchAsync(watchRoom, settings);
        }

        if (args.Length > 0 && args[0] == "--qr")
        {
            var positional = new List<string>();

            for (var index = 1; index < args.Length; index++)
            {
                var argument = args[index];

                if (argument is "--anonymous-level" or "--anonymous-category" or "--anonymous-categories")
                {
                    index++;
                    continue;
                }

                if (!argument.StartsWith("--", StringComparison.Ordinal)) positional.Add(argument);
            }

            var imagePath = positional.Count > 0 ? positional[0] : "qr.png";
            var targets = positional.Count > 1 && long.TryParse(positional[1], out var target) ? new[] { target } : [];

            AnonymousSettings settings;

            try
            {
                settings = AnonymousSettings.Parse(args);
            }
            catch (ArgumentException exception)
            {
                Log.Error(exception.Message);
                return Task.CompletedTask;
            }

            // Grouped output is the default; --stream keeps the socket open and prints messages as they arrive.
            var options = new PmOptions(imagePath, targets, args.Contains("--stream"),
                args.Contains("--backfill"), settings.PrivateMessages);

            return RunPrivateMessageAsync(options);
        }

        if (args.Length == 0 || !long.TryParse(args[0], out var id)) return Task.CompletedTask;

        using EventWaitHandle ewh = new(false, EventResetMode.ManualReset);

        var retry = 0;
        var resetTimer = new Timer(30000);
        resetTimer.Elapsed += (_, _) => { retry = 0; };

        var loggerFactory = new LoggerFactory().AddSerilog();
        Client client = new(loggerFactory.CreateLogger<Client>());

        using var cards = new UserCardClient(client.Cookies, loggerFactory.CreateLogger<UserCardClient>());
        var directory = new UserDirectory(cards);

        client.Handler += (sender, messageType, payload) => HandleSignal(sender, messageType, payload, directory);
        client.OnEnd += () =>
        {
            if (retry < 3)
            {
                if (retry > 0)
                {
                    resetTimer.Stop();
                }

                Log.Information("Client closed, retrying");
                retry++;
                resetTimer.Start();

                _ = client.StartAsync(id);
            }
            else
            {
                Log.Information("Client closed, maybe live is end");
                ewh.Set();
            }
        };

        _ = client.StartAsync(id);

        if (args.Length > 1) _ = RunPrivateMessageSocketAsync(client, loggerFactory.CreateLogger<ImClient>(), directory);

        ewh.WaitOne();

        return Task.CompletedTask;
    }

    /// <summary>Restores the saved login, and falls back to a QR challenge when the caller passes <paramref name="allowQr"/>.</summary>
    /// <remarks>
    /// The check exchanges the saved cookies for an app token; rejected cookies yield a visitor token,
    /// a mailbox. A terminal cannot draw the code, so the QR also goes to a PNG.
    /// </remarks>
    private static async Task<LinkIdentity?> ResolveLoginAsync(Client client, string imagePath, bool allowQr)
    {
        Log.Information("Login file: {Path}", LoginStore.DefaultPath);

        var identity = await client.TryRestoreLoginAsync();

        if (identity is not null || !allowQr) return identity;

        identity = await client.LoginWithQrCodeAsync(challenge =>
        {
            File.WriteAllBytes(imagePath, challenge.ToPngBytes());

            var modules = QrCodeImage.ExtractModules(QrCodeImage.DecodePng(challenge.ToPngBytes()));
            Console.WriteLine(QrCodeImage.ToConsoleText(modules, useAnsi: !Console.IsOutputRedirected));

            Log.Information("Scan the code above, or {Path}, before {ExpiresAt:HH:mm:ss}",
                Path.GetFullPath(imagePath), challenge.ExpiresAt);
        });

        return identity;
    }

}
