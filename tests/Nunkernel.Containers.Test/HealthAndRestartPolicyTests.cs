using Nunkernel.Containers.DockerApi;

namespace Nunkernel.Containers.Test;

/// <summary>Health checks and restart policies as Docker reads and applies them (no machine).</summary>
public sealed class HealthAndRestartPolicyTests
{
    [Fact]
    public void ParsesRestartPoliciesAsDocker()
    {
        Assert.Equal(ContainerRestartPolicy.OnFailure(3), ContainerRestartPolicy.Parse("on-failure:3"));
        Assert.Equal(ContainerRestartPolicy.OnFailure(), ContainerRestartPolicy.Parse("on-failure"));
        Assert.Equal(ContainerRestartPolicy.Always, ContainerRestartPolicy.Parse("always"));
        Assert.Equal(ContainerRestartPolicy.UnlessStopped, ContainerRestartPolicy.Parse("unless-stopped"));
        Assert.Equal(ContainerRestartPolicy.No, ContainerRestartPolicy.Parse("no"));
        Assert.Equal(ContainerRestartPolicy.No, ContainerRestartPolicy.FromName("", 5));    // what Docker before 25 sent
        Assert.Equal("on-failure:3", ContainerRestartPolicy.OnFailure(3).ToString());
        Assert.Equal("unless-stopped", ContainerRestartPolicy.UnlessStopped.Name);

        Assert.Contains("can only be used with 'on-failure'", Assert.Throws<FormatException>(() => ContainerRestartPolicy.Parse("always:2")).Message);
        Assert.Contains("cannot be negative", Assert.Throws<FormatException>(() => ContainerRestartPolicy.Parse("on-failure:-1")).Message);
        Assert.Contains("unknown policy 'sometimes'", Assert.Throws<FormatException>(() => ContainerRestartPolicy.Parse("sometimes")).Message);
        Assert.Throws<FormatException>(() => ContainerRestartPolicy.Parse("on-failure:x"));
    }

    [Fact]
    public void MergesAndChecksHealthChecksAsDocker()
    {
        var image = new ContainerHealthCheck { Test = ["CMD", "check"], Interval = TimeSpan.FromSeconds(10), Retries = 5 };
        var merged = new ContainerHealthCheck { Interval = TimeSpan.FromSeconds(1) }.Over(image);
        Assert.Equal(["CMD", "check"], merged.Test);
        Assert.Equal(TimeSpan.FromSeconds(1), merged.Interval);
        Assert.Equal(5, merged.Retries);
        Assert.Equal(ContainerHealthCheck.None.Test, ContainerHealthCheck.None.Over(image).Test);
        Assert.False(ContainerHealthCheck.None.IsEnabled);
        Assert.True(ContainerHealthCheck.Shell("true").IsEnabled);
        Assert.Equal(["CMD", "pg_isready", "-q"], ContainerHealthCheck.Exec("pg_isready", "-q").Test);

        Assert.Throws<FormatException>(() => new ContainerHealthCheck { Test = ["CMD"] }.Validate());
        Assert.Contains("unknown health check type", Assert.Throws<FormatException>(() => new ContainerHealthCheck { Test = ["SHELL", "x"] }.Validate()).Message);
        Assert.Equal("Interval in Healthcheck cannot be less than 1ms",
            Assert.Throws<FormatException>(() => new ContainerHealthCheck { Interval = TimeSpan.FromTicks(5000) }.Validate()).Message);
        Assert.Equal("Retries in Healthcheck cannot be negative", Assert.Throws<FormatException>(() => new ContainerHealthCheck { Retries = -1 }.Validate()).Message);
    }

    [Fact]
    public void AppliesChecksAsDocker()
    {
        var started = DateTimeOffset.UtcNow;
        var check = new ContainerHealthCheck { Test = ["CMD", "x"], StartPeriod = TimeSpan.FromSeconds(10), Retries = 2 };
        ContainerHealthProbe Probe(int exitCode, double secondsAfterStart) => new(started.AddSeconds(secondsAfterStart), started.AddSeconds(secondsAfterStart + 0.1), exitCode, "");

        var health = new ContainerHealth(ContainerHealthStatus.Starting, 0, []);
        // In the start period, failures do not count
        health = HealthMonitor.Apply(health, Probe(1, 1), started, check);
        health = HealthMonitor.Apply(health, Probe(1, 2), started, check);
        Assert.Equal((ContainerHealthStatus.Starting, 0, 2), (health.Status, health.FailingStreak, health.Log.Count));
        // A pass ends it; failures count from then on, and the retries make it unhealthy
        health = HealthMonitor.Apply(health, Probe(0, 3), started, check);
        Assert.Equal(ContainerHealthStatus.Healthy, health.Status);
        health = HealthMonitor.Apply(health, Probe(1, 4), started, check);
        Assert.Equal((ContainerHealthStatus.Healthy, 1), (health.Status, health.FailingStreak));
        health = HealthMonitor.Apply(health, Probe(-1, 5), started, check);
        Assert.Equal((ContainerHealthStatus.Unhealthy, 2), (health.Status, health.FailingStreak));
        health = HealthMonitor.Apply(health, Probe(0, 6), started, check);
        Assert.Equal((ContainerHealthStatus.Healthy, 0, HealthMonitor.MaxLogEntries), (health.Status, health.FailingStreak, health.Log.Count));
        Assert.Equal(started.AddSeconds(2), health.Log[0].Start);
        // The changes, numbered (not the failure that kept it healthy)
        Assert.Equal([(1, ContainerHealthStatus.Healthy), (2, ContainerHealthStatus.Unhealthy), (3, ContainerHealthStatus.Healthy)],
            health.Changes.Select(c => (c.Number, c.Status)));
        Assert.Equal(started.AddSeconds(5.1), health.Changes[1].At);

        // After the start period, failures count while starting too
        health = HealthMonitor.Apply(new ContainerHealth(ContainerHealthStatus.Starting, 0, []), Probe(1, 11), started, check);
        Assert.Equal((ContainerHealthStatus.Starting, 1), (health.Status, health.FailingStreak));
        health = HealthMonitor.Apply(health, Probe(1, 12), started, check);
        Assert.Equal(ContainerHealthStatus.Unhealthy, health.Status);
    }

    [Fact]
    public void ReadsAndWritesDurationsAsGo()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), DockerSpecs.ParseDuration("30s"));
        Assert.Equal(TimeSpan.FromSeconds(90), DockerSpecs.ParseDuration("1m30s"));
        Assert.Equal(TimeSpan.FromMilliseconds(500), DockerSpecs.ParseDuration("500ms"));
        Assert.Equal(TimeSpan.FromMinutes(90), DockerSpecs.ParseDuration("1.5h"));
        Assert.Equal(TimeSpan.Zero, DockerSpecs.ParseDuration("0"));
        Assert.Throws<FormatException>(() => DockerSpecs.ParseDuration("30"));
        Assert.Throws<FormatException>(() => DockerSpecs.ParseDuration("1d"));

        Assert.Equal("1s", HealthMonitor.GoDuration(TimeSpan.FromSeconds(1)));
        Assert.Equal("300ms", HealthMonitor.GoDuration(TimeSpan.FromMilliseconds(300)));
        Assert.Equal("1m30s", HealthMonitor.GoDuration(TimeSpan.FromSeconds(90)));
        Assert.Equal("30s", HealthMonitor.GoDuration(ContainerHealthCheck.DefaultTimeout));
    }
}
