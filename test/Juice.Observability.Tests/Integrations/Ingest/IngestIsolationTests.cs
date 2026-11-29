namespace Juice.Observability.Tests.Integrations.Ingest
{
    /// <summary>
    /// The Ingest tests that change a stack (issue or revoke a token, restart its Collector) run only against a stack set apart for the tests, never the
    /// shared demo that LocalStack falls back to (review of I3 C).
    /// </summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class IngestIsolationTests
    {
        private static Func<string, string?> Env(params (string Name, string? Value)[] values) => name => values.FirstOrDefault(v => v.Name == name).Value;

        [Fact]
        public void Without_an_isolated_stack_state_changing_tests_skip()
        {
            // The fallback to the main checkout's stack: nothing set.
            Assert.NotNull(IngestStack.IsolationProblem(Env()));
            // A project name alone is not enough, and neither is the folder alone.
            Assert.NotNull(IngestStack.IsolationProblem(Env(("COMPOSE_PROJECT_NAME", "juice-obs-e2e"))));
            Assert.NotNull(IngestStack.IsolationProblem(Env(("JUICE_STACK_DEPLOY", "/tmp/stack"))));
            Assert.NotNull(IngestStack.IsolationProblem(Env(("JUICE_STACK_DEPLOY", " "), ("COMPOSE_PROJECT_NAME", "juice-obs-e2e"))));
        }

        [Fact]
        public void The_shared_demo_project_is_never_isolated_whatever_its_case()
        {
            foreach (var project in new[] { "juice-observability", "Juice-Observability", " juice-observability " })
            {
                Assert.NotNull(IngestStack.IsolationProblem(Env(("JUICE_STACK_DEPLOY", "/tmp/stack"), ("COMPOSE_PROJECT_NAME", project))));
            }
        }

        [Fact]
        public void An_isolated_stack_with_its_own_project_may_be_changed()
        {
            Assert.Null(IngestStack.IsolationProblem(Env(("JUICE_STACK_DEPLOY", "/tmp/stack"), ("COMPOSE_PROJECT_NAME", "juice-obs-e2e-1a2b"))));
        }
    }
}
