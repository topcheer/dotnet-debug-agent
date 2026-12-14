using Xunit;

namespace DebugAgent.Tests;

// The M8 contract tool tests that touch process-wide registrations (locks, pools, session stores,
// Redis clients, jobs, CPU profile state) run one after another and not next to the other classes.
[CollectionDefinition("ContractTools", DisableParallelization = true)]
public class ContractToolsCollection
{
}
