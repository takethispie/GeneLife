using Arch.Core;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Application.Systems;
using Genelife.Values;

namespace Genelife.UnitTests.Systems;

public class JobSeekerSystemTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_MakesAdultAJobSeeker()
    {
        var world = World.Create();
        var entity = world.Create(new Alive(20));
        var system = new JobSeekerSystem(world, 0);

        system.Update();

        Assert.True(world.Has<JobSeeker>(entity));
        ref var seeker = ref world.Get<JobSeeker>(entity);
        Assert.True(seeker.IsLookingForWork);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_DoesNotMakeMinorAJobSeeker()
    {
        var world = World.Create();
        var entity = world.Create(new Alive(10));
        var system = new JobSeekerSystem(world, 0);

        system.Update();

        Assert.False(world.Has<JobSeeker>(entity));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_DoesNotMakeEmployedGenosAJobSeeker()
    {
        var world = World.Create();
        var company = world.Create();
        var office = world.Create();
        var entity = world.Create(
            new Alive(25),
            new Employee(company, office, "Dev", Money.FromUnits(3000m))
        );
        var system = new JobSeekerSystem(world, 0);

        system.Update();

        Assert.False(world.Has<JobSeeker>(entity));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_DoesNotDuplicateJobSeeker()
    {
        var world = World.Create();
        var entity = world.Create(new Alive(20));
        var system = new JobSeekerSystem(world, 0);

        system.Update();
        system.Update();

        Assert.True(world.Has<JobSeeker>(entity));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_AddsJobSeekerToAllEligibleGenosesAfterQuery()
    {
        var world = World.Create();
        var adult = world.Create(new Alive(18));
        var olderAdult = world.Create(new Alive(40));
        var minor = world.Create(new Alive(17));
        var system = new JobSeekerSystem(world, 0);

        system.Update();

        Assert.True(world.Has<JobSeeker>(adult));
        Assert.True(world.Has<JobSeeker>(olderAdult));
        Assert.False(world.Has<JobSeeker>(minor));

        // Original components and entities survive the archetype migration.
        Assert.True(world.IsAlive(adult));
        Assert.True(world.IsAlive(olderAdult));
        Assert.True(world.IsAlive(minor));
        Assert.Equal(18, world.Get<Alive>(adult).Age);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_MakesAnAbsentPlayerAdultASeekerButNotAnOnlineOne()
    {
        var world = World.Create();
        var away = world.Create(new Alive(20), new PlayerControlled("away"), new Absent(1));
        var here = world.Create(new Alive(20), new PlayerControlled("here"));
        var system = new JobSeekerSystem(world, 0);

        system.Update();

        // The offline player's genos recovers a JobSeeker like an NPC; the online
        // player's genos is managed by the player, not the AI.
        Assert.True(world.Has<JobSeeker>(away));
        Assert.False(world.Has<JobSeeker>(here));
    }
}