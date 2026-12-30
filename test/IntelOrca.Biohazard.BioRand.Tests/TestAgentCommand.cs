#nullable enable
using System;
using IntelOrca.Biohazard.BioRand.REE.Commands;
using Spectre.Console.Cli;
using Xunit;

namespace IntelOrca.Biohazard.BioRand.Common.Tests
{
    [Collection(EnvironmentCollection)]
    public sealed class TestAgentCommand : IDisposable
    {
        /// <summary>For tests that use the client ID and secret environment variables, which must not run in parallel.</summary>
        public const string EnvironmentCollection = "Client credentials environment";

        private readonly string? _originalId = Environment.GetEnvironmentVariable(AgentCommand.ClientIdVariable);
        private readonly string? _originalSecret = Environment.GetEnvironmentVariable(AgentCommand.ClientSecretVariable);

        public void Dispose() => SetEnvironment(_originalId, _originalSecret);

        [Fact]
        public void OptionsAreUsed()
        {
            SetEnvironment(null, null);
            Assert.Equal(("id", "secret"), Parse("--client-id", "id", "--client-secret", "secret"));
        }

        [Fact]
        public void EnvironmentIsUsedWhenOptionsAreOmitted()
        {
            SetEnvironment("env-id", "env-secret");
            Assert.Equal(("env-id", "env-secret"), Parse());
        }

        [Fact]
        public void OptionsWinOverEnvironment()
        {
            SetEnvironment("env-id", "env-secret");
            Assert.Equal(("id", "secret"), Parse("--client-id", "id", "--client-secret", "secret"));
            Assert.Equal(("id", "env-secret"), Parse("--client-id", "id"));
        }

        [Theory]
        [InlineData(null, "env-secret", "--client-id", "BIORAND_CLIENT_ID")]
        [InlineData("env-id", null, "--client-secret", "BIORAND_CLIENT_SECRET")]
        public void MissingCredentialIsAClearError(string? id, string? secret, string option, string variable)
        {
            SetEnvironment(id, secret);
            var app = new CommandApp<AgentCommand>();
            app.Configure(config => config.PropagateExceptions());

            var ex = Assert.ThrowsAny<CommandAppException>(() => app.Run(["https://example.test", "-i", "input.pak"]));
            Assert.Contains(option, ex.Message);
            Assert.Contains(variable, ex.Message);
        }

        private static void SetEnvironment(string? id, string? secret)
        {
            Environment.SetEnvironmentVariable(AgentCommand.ClientIdVariable, id);
            Environment.SetEnvironmentVariable(AgentCommand.ClientSecretVariable, secret);
        }

        /// <summary>Parses a real command line, without running the agent.</summary>
        private static (string?, string?) Parse(params string[] options)
        {
            var result = default((string?, string?));
            var app = new CommandApp();
            app.Configure(config =>
            {
                config.PropagateExceptions();
                config.AddDelegate<AgentCommand.Settings>("agent", (_, settings) =>
                {
                    result = (settings.GetClientId(), settings.GetClientSecret());
                    return 0;
                });
            });
            Assert.Equal(0, app.Run(["agent", "https://example.test", "-i", "input.pak", .. options]));
            return result;
        }
    }
}
