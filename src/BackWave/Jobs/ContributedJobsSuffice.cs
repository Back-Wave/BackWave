namespace BackWave.Jobs;

/// <summary>
/// Registered by a package whose own job registrations are enough for a whole host, such as
/// <c>UseAgents</c>. With it, <c>AddBackWave</c> needs no <c>UseJobs</c> or <c>UseRegistry</c>.
/// </summary>
internal sealed class ContributedJobsSuffice;
