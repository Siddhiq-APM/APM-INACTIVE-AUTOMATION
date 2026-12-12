using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;

/// <summary>Minimal IWebHostEnvironment stub for store tests.</summary>
public sealed class TestEnv(string root) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "ApmIa.Tests";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string ContentRootPath { get; set; } = root;
    public string EnvironmentName { get; set; } = "Testing";
    public string WebRootPath { get; set; } = root;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
