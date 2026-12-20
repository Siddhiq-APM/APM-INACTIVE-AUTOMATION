namespace ApmIa;

public sealed class MonitorOptions
{
    public string DataDirectory { get; set; } = "data";
    public string PythonExecutable { get; set; } = "python";
    public string CommandApiUrl { get; set; } = "https://apmconnect.app/api/AdminAPI/SendDeviceCommand";
    public string ApmApiUrl { get; set; } = "https://apmconnect.app/api/AdminAPI/GetDeviceDetailsWithTracking";
    public string TnWorkerScript { get; set; } = "workers/tn_check.py";
    public bool RequireChromeWorkers { get; set; } = true;
}
