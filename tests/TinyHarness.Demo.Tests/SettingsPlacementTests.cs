using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using TinyHarness.Configuration;
using TinyHarness.Core;
using TinyHarness.Wpf.Settings;
using Xunit;

namespace TinyHarness.Demo.Tests;

public sealed class SettingsPlacementTests
{
    [Fact]
    public async Task AiAndWechatSettingsDoNotDuplicateTheWechatModelPicker()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var binding = new ModelBinding(new("offline", "activity-plan"), new Offline(), new());
                var file = Path.Combine(Path.GetTempPath(), "harness-settings-test-" + Guid.NewGuid().ToString("N"), "ai-settings.json");
                var config = new ConfigurationService(file, new DpapiSecretProtector(), [], binding);
                var ai = new AiSettingsView(config);
                var wechat = new WechatSettingsView();

                Assert.Null(ai.FindName("WechatModel"));
                Assert.Null(ai.FindName("WechatThinking"));
                Assert.NotNull(wechat.FindName("WechatModelSelector"));
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class Offline : IChatModel
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new TextDelta("隔离配置用例");
        }
    }
}
