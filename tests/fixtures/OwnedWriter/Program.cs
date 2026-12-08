if (args.Length == 0 && File.Exists("nexus-editor-fixture"))
{
    File.WriteAllText("nexus-editor-started", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    while (!File.Exists("nexus-editor-exit")) await Task.Delay(20);
    return 0;
}
if (await FixtureExtensions.RunAsync(args) is { } pluginExit) return pluginExit;
if (args is ["preview-domain-owner", .. var previewDomainArgs]) return await PreviewOwnerFixture.RunAsync(previewDomainArgs);
if (args is ["capture-window-fixture", .. var windowCaptureArgs]) return WindowCaptureFixture.Run(windowCaptureArgs);
if (args is ["provider-fixture-worker", .. var providerArgs]) return await ExecutionProviderFixture.RunAsync(providerArgs);
if (args is ["info", "-v", "all"] && File.Exists(Path.Combine(AppContext.BaseDirectory, "mumu-discovery-fixture.json")))
    return await MuMuDiscoveryFixture.RunAsync(false);
if (args is ["mumu-discovery-fixture-child"] && File.Exists(Path.Combine(AppContext.BaseDirectory, "mumu-discovery-fixture.json")))
    return await MuMuDiscoveryFixture.RunAsync(true);
if (args is ["execution-hook", .. var executionHookArgs]) return await ExecutionHookFixture.RunAsync(executionHookArgs);
if (args is ["file-log-output", .. var fileLogArgs]) return await LogOutputFixture.RunAsync(fileLogArgs);
if (args is ["process-output", .. var processOutputArgs]) return await ProcessOutputFixture.RunAsync(processOutputArgs);
if (args is ["configuration-run-recovery", .. var runRecoveryArgs]) return await RunCrashFixture.RunAsync(runRecoveryArgs);
if (args is ["configuration-editor-writer", .. var editorWriterArgs]) return await EditorWriterFixture.RunAsync(editorWriterArgs);

if (args is ["secret-store-read-harness", .. var secretHarnessArgs]) return await SecretStoreFixture.HarnessAsync(secretHarnessArgs);
if (args is ["secret-store-read", .. var secretReadArgs]) return await SecretStoreFixture.ReadAsync(secretReadArgs);

if (args is ["history-dataset", .. var datasetArgs]) return HistoryDatasetFixture.Run(datasetArgs);
if (args is ["history-dataset-harness", .. var datasetHarnessArgs]) return await HistoryDatasetHarness.RunAsync(datasetHarnessArgs);
if (args is ["desktop-exit", .. var exitArgs]) return await DesktopExitFixture.RunAsync(exitArgs);
if (args is ["desktop-http", var address, var requestPath, var resultPath, var forgedPid])
{
    using var http = new HttpClient { BaseAddress = new Uri(address) };
    http.DefaultRequestHeaders.Add("X-Nexus-Process-Id", forgedPid);
    http.DefaultRequestHeaders.Add("X-Nexus-Client", "native");
    using var session = await http.GetAsync("control/v1/desktop/session");
    using var content = new ByteArrayContent(File.ReadAllBytes(requestPath));
    content.Headers.ContentType = new("application/json");
    using var action = await http.PostAsync("control/v1/desktop/authorize", content);
    OwnedFixtureEvidence.WriteReport(resultPath + ".prepared", new { sessionStatus = (int)session.StatusCode, actionStatus = (int)action.StatusCode });
    File.Move(resultPath + ".prepared", resultPath);
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}
if (args is ["fixture-idle", var ready])
    OwnedFixtureEvidence.WriteReport(ready, new { processId = Environment.ProcessId });
else if (args is [var outputPath, var nonce])
{
    OwnedFixtureEvidence.WriteReport(outputPath + ".prepared", new { processId = Environment.ProcessId, nonce });
    File.Move(outputPath + ".prepared", outputPath);
}
else return 2;
await Task.Delay(Timeout.InfiniteTimeSpan);
return 0;
