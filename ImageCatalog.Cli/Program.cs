using CommandLine;
using ImageCatalog.Cli;

string[] referenceActions = ["--restore-xmp", "--analyze-references", "--resolve-people-references", "--check-analysis-freshness"];
string[] inferenceOptions = ["--instruction", "--model", "--ollama-url", "--force", "--state", "--readers", "--ai-workers",
    "--queue-capacity", "--context-window", "--num-predict", "--think", "--show-thinking", "--context-batch-chars", "--timeout"];
string[] similarityOptions = ["--similarity-top", "--similarity-minimum"];

var switches = args.Select(argument => argument.Split('=')[0]).ToHashSet(StringComparer.Ordinal);
if (switches.Overlaps(referenceActions))
{
    if (!switches.Contains("--analyze-references") && switches.Overlaps(inferenceOptions) ||
        switches.Contains("--filter") && !switches.Contains("--check-analysis-freshness")) return 2;
    return await Parser.Default.ParseArguments<ReferenceOptions>(args).MapResult(ReferenceCommand.RunAsync, _ => Task.FromResult(2));
}
if (args.Contains("--sync-people-xmp"))
    return await Parser.Default.ParseArguments<PeopleSyncOptions>(args).MapResult(PeopleSyncCommand.RunAsync, ParseFailure);
return await Parser.Default.ParseArguments<Options>(args).MapResult(RunStandard, ParseFailure);

/// <summary>Revalidates the exclusive catalog commands with their own strict grammar.</summary>
Task<int> RunStandard(Options options)
{
    if (options.GroupPeoplePolicy is not null) return RunExclusive<GroupingOptions>(options);
    if (options.SimilarOccurrence is not null || options.SimilarityProvider is not null || switches.Overlaps(similarityOptions))
        return RunExclusive<SimilarityOptions>(options);
    return options.RecognitionModel is null ? AnalysisCommand.RunAsync(options) : RunExclusive<RecognitionOptions>(options);
}

/// <summary>Rejects arguments outside the grammar of the selected command.</summary>
Task<int> RunExclusive<TGrammar>(Options options) =>
    Parser.Default.ParseArguments<TGrammar>(args).MapResult(_ => AnalysisCommand.RunAsync(options), ParseFailure);

/// <summary>Returns a successful exit only for parser-generated help and version requests.</summary>
static Task<int> ParseFailure(IEnumerable<Error> errors) =>
    Task.FromResult(errors.All(error => error is HelpRequestedError or VersionRequestedError) ? 0 : 1);
