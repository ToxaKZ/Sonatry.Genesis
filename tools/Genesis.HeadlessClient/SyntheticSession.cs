using System.Diagnostics;
using System.Text.Json;
using Genesis.Application;
using Genesis.Contracts;

static class SyntheticSession
{
    private sealed record AudioPhrase(int Id, string Expected, string Text, double AsrMs, string Wav);
    private sealed record SessionAudio(AudioPhrase[] Setup, AudioPhrase[] Results, AudioPhrase[] Retries, AudioPhrase[] After);
    private sealed record Result(int Id, string Expected, string Recognized, double AsrMs, long ServerMs,
        string ResultCode, bool FirstAttempt, bool Corrected, string? Detail, double? ApplyMs, int? CompileMs,
        string? RetryTranscript = null, double? RetryAsrMs = null);
    private sealed record Review(DialogueUpdate? Dialogue, CommandUpdate? Command)
    {
        public string Code => Command?.code ?? Dialogue?.state ?? "Unknown";
        public string? Message => Command?.message ?? Dialogue?.message;
    }

    public static void Run(Smoke smoke, string audioReport, string output)
    {
        var audio = Load(audioReport);
        var phrases = audio.Results;
        if (phrases.Length != 20)
            throw new InvalidOperationException("The synthetic playtest requires exactly 20 ordered audio phrases.");

        var player = smoke.Controller;
        string? dialogue = null;
        var results = new List<Result>();
        var setup = new List<object>();
        var skippedConfirmations = phrases.Where(phrase => phrase.Expected is "Да" or "Подтверждаю")
            .Select(phrase => phrase.Id).ToArray();
        string[] deck = ["thunder", "frost", "vortex", "barracks", "infantry", "tank"];
        try
        {
            if (audio.Setup.Length > 0)
            {
                var loadout = Submit(audio.Setup[0].Text, "voice", (int)Math.Round(audio.Setup[0].AsrMs), null, 0);
                if (!Scheduled(loadout))
                    throw new InvalidOperationException($"Voice loadout failed: {loadout.Message}");
                setup.Add(new { audio = audio.Setup[0], result = loadout.Code });
                foreach (var confirmation in audio.Setup.Skip(1))
                    setup.Add(new { audio = confirmation, result = "SkippedLegacyConfirmation" });
                Console.WriteLine("PASS deck selected directly from synthesized audio");
            }
            else
            {
                player.Send("OrderProposal", new OrderInput { kind = "Loadout", deck = deck });
            }
            smoke.Until(() => player.Frame?.phase == "Preparation" && player.Frame.deck.Order().SequenceEqual(deck.Order()),
                "synthetic session loadout");

            Step(0, response => response.Dialogue is { state: "NeedsClarification", missing: "sector" }
                && player.Frame is { materials: 600 } frame && frame.entities.Length == 0);
            Step(1, Scheduled, _ => player.Frame!.entities.Any(entity => entity.typeId == "thunder" && entity.sector == "A12"
                && player.Frame.namingTasks.Any(task => task.entityId == entity.id)));
            int thunder = Unit("thunder").id;
            Step(3, Scheduled, _ => Active("thunder", "Тоха", "A12") && Unit("thunder").id == thunder, entity: thunder);
            Step(5, Scheduled, _ => Active("frost", "Иней", "A11"));
            Step(7, Scheduled, _ => Active("vortex", "Омут", "B11"));
            Step(9, Scheduled, _ =>
            {
                var plan = player.Frame!.programs.SingleOrDefault()?.plan;
                return plan is { baseVersion: 1, rules.Length: 3 } && plan.rules[0].groupSize == 3
                    && plan.rules[0].entityId == Unit("vortex").id
                    && plan.rules[1].@event == "GroupPulled" && plan.rules[1].sourceEntityId == Unit("vortex").id
                    && plan.rules[1].entityId == Unit("frost").id
                    && plan.rules[2].@event == "TargetsFrozen" && plan.rules[2].sourceEntityId == Unit("frost").id
                    && plan.rules[2].entityId == thunder;
            });
            string program = player.Frame!.programs.Single().plan.programId;
            Step(11, response => response.Dialogue is { state: "Info", view: "Tactic" } update && update.viewEntityId == thunder);
            Step(12, response => Scheduled(response) && response.Command!.entityId == thunder, review =>
                Unit("thunder") is { temporaryOrder: "Fire" } unit
                && unit.temporaryUntilTick == review.Command!.applyAtTick + 8L * player.Info!.tickRate);
            Step(14, response => response.Dialogue is { state: "Info" } update && update.message.StartsWith("Запрет", StringComparison.Ordinal));
            Step(15, response => response.Dialogue is { state: "Info", view: "Radio", viewId: "all" });
            Step(16, Scheduled, _ => Active("barracks", "Север", "C5"));
            Step(18, response => Scheduled(response) && response.Command!.entityId == Unit("barracks").id,
                _ => player.Frame!.entities.Any(entity => entity.typeId == "infantry"
                    && player.Frame.namingTasks.Any(task => task.entityId == entity.id)));
            smoke.Until(() => Unit("thunder").temporaryOrder is null
                && player.Frame!.programs.Any(item => item.plan.programId == program && item.plan.baseVersion == 1),
                "temporary order expired and the original program remained installed", 16000);

            if (audio.After.Length == 2)
            {
                var map = Submit(audio.After[0].Text, "voice", (int)Math.Round(audio.After[0].AsrMs), null, 0);
                if (map.Dialogue is not { view: "Sector", viewId: "A12" })
                    throw new InvalidOperationException($"Voice sector focus failed: {map.Message}");
                var start = Submit(audio.After[1].Text, "voice", (int)Math.Round(audio.After[1].AsrMs), null, 0);
                if (!Scheduled(start))
                    throw new InvalidOperationException($"Voice wave start failed: {start.Message}");
                smoke.Until(() => player.Frame?.phase == "Wave", "wave started by voice");
                setup.Add(new { audio = audio.After[0], result = map.Code });
                setup.Add(new { audio = audio.After[1], result = start.Code });
                Console.WriteLine("PASS sector focus and wave start from synthesized audio");
            }
        }
        finally
        {
            var report = new
            {
                source = "locally synthesized Russian PCM, transcribed by the packaged Sonatry/Parakeet worker",
                model = "gpt-6-luna",
                results, setup,
                skippedConfirmations,
                recorded = phrases.Length,
                allRetriesUsedAudio = audio.Retries.Length > 0,
                firstAttempt = results.Count(item => item.FirstAttempt),
                corrected = results.Count(item => item.Corrected),
                requested = phrases.Length - skippedConfirmations.Length
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions(GameJson.Options) { WriteIndented = true }));
            Console.WriteLine($"Synthetic intents succeeded on first attempt {report.firstAttempt}/{report.requested}; corrected {report.corrected}; "
                + $"skipped old confirmations {skippedConfirmations.Length}; report {output}");
        }

        void Step(int index, Func<Review, bool> expect, Func<Review, bool>? changed = null, int entity = 0)
        {
            var phrase = phrases[index];
            var timer = Stopwatch.StartNew();
            var review = Submit(phrase.Text, "voice", (int)Math.Round(phrase.AsrMs), dialogue, entity);
            long serverMs = timer.ElapsedMilliseconds;
            bool correct = expect(review);
            var initial = review;
            AudioPhrase? retry = null;
            if (!correct)
            {
                if (review.Command?.code is "Scheduled" or "Applied")
                    throw new InvalidOperationException($"Synthetic phrase {phrase.Id} scheduled an unexpected command. Retry would duplicate it.");
                var mutable = review.Dialogue;
                string? context = !string.IsNullOrEmpty(mutable?.dialogueId) ? mutable.dialogueId : dialogue;
                retry = audio.Retries.FirstOrDefault(item => item.Id == phrase.Id);
                if (audio.Retries.Length > 0 && retry is null)
                    throw new InvalidOperationException($"No repeat recording for phrase {phrase.Id}: {review.Message}");
                review = retry is not null
                    ? Submit(retry.Text, "voice", (int)Math.Round(retry.AsrMs), context, entity)
                    : Submit(phrase.Expected, "corrected", 0, context, entity, !string.IsNullOrEmpty(context));
                if (!expect(review))
                {
                    results.Add(new(phrase.Id, phrase.Expected, phrase.Text, phrase.AsrMs, serverMs, initial.Code, false,
                        false, review.Message, null, initial.Dialogue?.compilationMs, retry?.Text, retry?.AsrMs));
                    throw new InvalidOperationException($"Synthetic command {phrase.Id} failed even after correction: {review.Message}");
                }
            }

            if (changed is not null)
                smoke.Until(() => changed(review), $"gameplay result for synthesized phrase {phrase.Id}", 16000);
            double? applied = changed is null ? null : timer.ElapsedMilliseconds;
            dialogue = review.Dialogue is { state: "NeedsClarification" } question ? question.dialogueId : null;
            results.Add(new(phrase.Id, phrase.Expected, phrase.Text, phrase.AsrMs, serverMs, initial.Code, correct,
                !correct, initial.Message, applied, review.Dialogue?.compilationMs, retry?.Text, retry?.AsrMs));
            Console.WriteLine($"{phrase.Id} {(correct ? "PASS" : "CORRECTED")} asr={phrase.AsrMs:0.0}ms server={serverMs}ms {review.Code}");
        }

        Review Submit(string value, string origin, int asrMs, string? context, int entity, bool edit = false)
        {
            string request = player.Utterance(value, context, entity, origin, asrMs, edit: edit);
            smoke.Until(() => player.Status(request) is not null || player.Dialogues.TryGetValue(request, out var state)
                && state.state != "Resolving", $"reply to artificial speech: {value}", 20000);
            return new(player.Dialogues.GetValueOrDefault(request), player.Status(request));
        }

        EntityView Unit(string type) => player.Frame!.entities.Single(entity => entity.typeId == type);
        bool Active(string type, string name, string sector) => player.Frame!.entities.Any(entity => entity.typeId == type && entity.sector == sector
            && string.Equals(entity.callsign, name, StringComparison.OrdinalIgnoreCase) && entity.lifeState == "Active");
    }

    private static SessionAudio Load(string input)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(input));
        if (document.RootElement.ValueKind == JsonValueKind.Array)
            return new([], document.RootElement.Deserialize<AudioPhrase[]>(GameJson.Options) ?? [], [], []);
        return document.RootElement.Deserialize<SessionAudio>(GameJson.Options)
            ?? throw new InvalidOperationException("No ASR results loaded.");
    }

    private static bool Scheduled(Review review) => review.Command?.code == "Scheduled" && review.Dialogue?.draft is null;
}
