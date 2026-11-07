using System.Runtime.CompilerServices;
using DynamicIsland.App.Services;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DynamicIsland.Tests
{
    internal static class TestAssemblyInitializer
    {
        [ModuleInitializer]
        internal static void Initialize()
        {
            // Install safe mocks globally across all tests in this assembly.
            // This guarantees unit and integration tests NEVER launch or foreground real desktop applications,
            // never close user windows, and never open real web browser URLs or folders on the developer's workstation.
            WindowsToolRegistry.ApplicationExecutionHandler = app =>
                new ToolExecutionResult(true, $"{app} opened successfully (mocked).");

            WindowsToolRegistry.ConfirmedCloseHandler = app =>
                new ToolExecutionResult(true, $"Closed {app} (mocked).");

            WindowsToolRegistry.UrlLaunchHandler = url =>
                new ToolExecutionResult(true, $"Opened URL {url} (mocked).");

            WindowsToolRegistry.FolderLaunchHandler = folder =>
                new ToolExecutionResult(true, $"Opened folder {folder} (mocked).", folder);

            WindowsToolRegistry.FileLaunchHandler = file =>
                new ToolExecutionResult(true, $"Opened file {file} (mocked).", file);

            WindowsToolRegistry.WindowControlHandler = (action, app) =>
                new ToolExecutionResult(true, $"{action} performed on {app} (mocked).");
        }
    }
}
