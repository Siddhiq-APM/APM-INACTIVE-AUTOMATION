// Add one `XTests.Run();` line per test class; each throws on failure.
StoreTests.Run();
ImportTests.Run();
StatusTests.Run();
TransitionTests.Run();
ReasonTests.Run();
ApmTests.Run();
TnQueueTests.Run();
MonitorTests.Run();
WatchdogTests.Run();
ApiTests.Run();
ReportTests.Run();
CategoryTests.Run();
IssueLogTests.Run();
UsageTests.Run();
DiagnosticsTests.Run();
WorkerIssueTests.Run();
DataResetTests.Run();
Console.WriteLine("ALL PASSED");
