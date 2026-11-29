// The module contract's CoreHost (a host resource, core 2.0 M5) shares its name with the tests' helper that builds the platform's host. In a file that imports both
// namespaces the name is ambiguous: the alias, which takes precedence over an imported namespace, says the tests mean their own.
global using CoreHost = Juice.Observability.Tests.Modules.CoreHost;
