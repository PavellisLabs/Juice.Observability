namespace Juice.Observability.Tests
{
    public class LocalStackResolutionTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "juice-ls-" + Guid.NewGuid().ToString("N"));

        public void Dispose() { if (System.IO.Directory.Exists(_root)) System.IO.Directory.Delete(_root, true); }

        private string Deploy(string checkout)
        {
            var dir = Path.Combine(_root, checkout, "deploy", "local");
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Env(string dir) => File.WriteAllText(Path.Combine(dir, ".env"), "A=b");

        private string Checkout(string name)
        {
            var bin = Path.Combine(_root, name, "test", "bin");
            System.IO.Directory.CreateDirectory(bin);
            System.IO.Directory.CreateDirectory(Path.Combine(_root, name, ".git"));
            return bin;
        }

        [Fact]
        public void The_checkouts_own_deploy_wins_over_the_variable_and_the_main_worktree()
        {
            var bin = Checkout("wt");
            var own = Deploy("wt"); Env(own);
            var configured = Deploy("cfg"); Env(configured);
            var main = Deploy("main"); Env(main);

            Assert.Equal(own, LocalStack.ResolveDeployDirectory(bin, k => k == "JUICE_LOCAL_DEPLOY" ? configured : null, _ => Path.Combine(_root, "main")));
        }

        [Fact]
        public void The_variable_wins_over_the_main_worktree_when_the_checkout_has_no_env()
        {
            var bin = Checkout("wt");
            Deploy("wt"); // folder without .env
            var configured = Deploy("cfg"); Env(configured);
            var main = Deploy("main"); Env(main);

            Assert.Equal(configured, LocalStack.ResolveDeployDirectory(bin,
                k => k == "JUICE_LOCAL_DEPLOY" ? configured : null, _ => Path.Combine(_root, "main")));
        }

        [Fact]
        public void The_main_worktree_is_used_last()
        {
            var bin = Checkout("wt");
            var main = Deploy("main"); Env(main);

            Assert.Equal(main, LocalStack.ResolveDeployDirectory(bin, _ => null, _ => Path.Combine(_root, "main")));
            // A variable pointing at a folder without .env is ignored.
            Assert.Equal(main, LocalStack.ResolveDeployDirectory(bin, k => k == "JUICE_LOCAL_DEPLOY" ? Path.Combine(_root, "nothing") : null, _ => Path.Combine(_root, "main")));
        }

        [Fact]
        public void An_isolated_stack_wins_over_the_checkouts_own_deploy()
        {
            var bin = Checkout("wt");
            var own = Deploy("wt"); Env(own);
            var isolated = Deploy("iso"); Env(isolated);

            Assert.Equal(isolated, LocalStack.ResolveDeployDirectory(bin, k => k == "JUICE_STACK_DEPLOY" ? isolated : null, _ => Path.Combine(_root, "wt")));
        }

        [Fact]
        public void An_isolated_stack_without_env_is_no_stack_never_the_shared_one()
        {
            var bin = Checkout("wt");
            var own = Deploy("wt"); Env(own);
            var empty = Deploy("iso");

            Assert.Null(LocalStack.ResolveDeployDirectory(bin, k => k == "JUICE_STACK_DEPLOY" ? empty : null, _ => Path.Combine(_root, "wt")));
        }


        [Fact]
        public void Ports_default_to_the_shared_stacks_only_when_opted_in()
        {
            Assert.Equal("8123", LocalStack.Resolve("JUICE_STACK_CLICKHOUSE_PORT", "8123", k => k == "JUICE_STACK_ALLOW_SHARED" ? "1" : null));
            Assert.Equal("127.0.0.1", LocalStack.Resolve("JUICE_STACK_HOST", "127.0.0.1", _ => null));
            var e = Assert.Throws<InvalidOperationException>(() => LocalStack.Resolve("JUICE_STACK_CLICKHOUSE_PORT", "8123", _ => null));
            Assert.Contains("JUICE_STACK_ALLOW_SHARED=1", e.Message);
        }

        [Fact]
        public void Without_any_stack_variable_no_stack_is_chosen()
        {
            Assert.False(LocalStack.StackChosen(["PATH", "JUICE_LOCAL_DEPLOY"]));
            Assert.True(LocalStack.StackChosen(["PATH", "JUICE_STACK_HOST"]));
        }

        [Fact]
        public void An_isolated_stack_without_its_ports_fails_fast_instead_of_using_the_shared_ones()
        {
            Func<string, string?> isolated = k => k == "JUICE_STACK_DEPLOY" ? "/some/stack" : k == "JUICE_STACK_API_PORT" ? "5999" : null;
            Assert.Equal("5999", LocalStack.Resolve("JUICE_STACK_API_PORT", "5180", isolated));
            Assert.Equal("127.0.0.1", LocalStack.Resolve("JUICE_STACK_HOST", "127.0.0.1", isolated));
            var e = Assert.Throws<InvalidOperationException>(() => LocalStack.Resolve("JUICE_STACK_CLICKHOUSE_PORT", "8123", isolated));
            Assert.Contains("JUICE_STACK_CLICKHOUSE_PORT", e.Message);
            // Only some JUICE_STACK_* set, no opt-in: still an error.
            Assert.Throws<InvalidOperationException>(() => LocalStack.Resolve("JUICE_STACK_CLICKHOUSE_PORT", "8123", k => k == "JUICE_STACK_API_PORT" ? "5999" : null));
        }

        [Fact]
        public void Nothing_found_is_null_so_ci_skips()
        {
            var bin = Checkout("wt");
            Deploy("main");

            Assert.Null(LocalStack.ResolveDeployDirectory(bin, _ => null, _ => Path.Combine(_root, "main")));
            Assert.Null(LocalStack.ResolveDeployDirectory(bin, _ => null, _ => null));
        }
    }
}
