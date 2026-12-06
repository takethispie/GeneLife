using Arch.Core;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Enums;
using Genelife.Application.Systems;
using Genelife.Values;

namespace Genelife.UnitTests.Systems;

public class HiringSystemTests
{
    private static (World World, Entity Company, Entity Office, Entity Posting) SetupPosting(
        World world, string position = "Dev", decimal salary = 3000m, Genelife.Enums.Skill requirements = Genelife.Enums.Skill.None)
    {
        var company = world.Create(new CompanyName("Acme"));
        var office = world.Create(new Office("HQ", company));
        var posting = world.Create(new JobPosting(company, office, position, Money.FromUnits(salary), requirements));
        return (world, company, office, posting);
    }

    private static Entity AddSeeker(World world, int age = 20, Genelife.Enums.Skill skills = Genelife.Enums.Skill.None, decimal desiredSalary = 1000m)
    {
        return world.Create(
            new Alive(age),
            new JobSeeker(true, skills, Money.FromUnits(desiredSalary))
        );
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_CreatesApplicationForSeeker()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, _, _, posting) = SetupPosting(world);
        world.Create(new OpenPosition(posting));
        AddSeeker(world);

        var system = new HiringSystem(world, index, 0);
        system.Update();

        var query = new QueryDescription().WithAll<JobApplication>();
        int count = 0;
        world.Query(in query, (ref JobApplication app) => count++);
        Assert.Equal(1, count);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_StoresPostingDetailsOnApplication()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, company, _, posting) = SetupPosting(world);
        world.Create(new OpenPosition(posting));
        AddSeeker(world);

        var system = new HiringSystem(world, index, 0);
        system.Update();

        var applications = new List<JobApplication>();
        var query = new QueryDescription().WithAll<JobApplication>();
        world.Query(in query, (ref JobApplication app) => applications.Add(app));

        var application = Assert.Single(applications);
        Assert.Equal("Dev", application.Position);
        Assert.Equal(company, application.Company);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_PreservesApplicationDetailsAfterPostingIsClosed()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, company, _, posting) = SetupPosting(world);
        world.Create(new OpenPosition(posting));
        AddSeeker(world);

        var system = new HiringSystem(world, index, 0);
        system.Update();
        system.Update();

        Assert.True(world.IsAlive(posting));
        Assert.True(world.Get<JobPosting>(posting).IsClosed);

        var applications = new List<JobApplication>();
        var query = new QueryDescription().WithAll<JobApplication>();
        world.Query(in query, (ref JobApplication app) => applications.Add(app));

        var application = Assert.Single(applications);
        Assert.Equal("Dev", application.Position);
        Assert.Equal(company, application.Company);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_HiresApplicantAndRemovesJobSeeker()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, company, _, posting) = SetupPosting(world);
        world.Create(new OpenPosition(posting));
        var seeker = AddSeeker(world);

        var system = new HiringSystem(world, index, 0);

        // First update: seeker applies
        system.Update();
        // Second update: application is evaluated and hired
        system.Update();

        Assert.True(world.Has<Employee>(seeker));
        Assert.False(world.Has<JobSeeker>(seeker));
        ref var employee = ref world.Get<Employee>(seeker);
        Assert.Equal(company, employee.Company);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_UpdatesEmploymentIndexOnHire()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, company, _, posting) = SetupPosting(world);
        world.Create(new OpenPosition(posting));
        var seeker = AddSeeker(world);

        var system = new HiringSystem(world, index, 0);
        system.Update();
        system.Update();

        Assert.Equal(1, index.CountEmployees(company));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_DoesNotHireWhenNoOpenPositions()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, _, _, posting) = SetupPosting(world);
        // No OpenPosition entity created
        var seeker = AddSeeker(world);

        var system = new HiringSystem(world, index, 0);
        system.Update();
        system.Update();

        Assert.False(world.Has<Employee>(seeker));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_RejectsApplicationWhenNoSeatAvailable()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, _, _, posting) = SetupPosting(world);
        world.Create(new OpenPosition(posting));
        AddSeeker(world);
        AddSeeker(world);

        var system = new HiringSystem(world, index, 0);
        system.Update(); // both apply
        system.Update(); // one hired, one rejected

        // Exactly one employee
        var employeeQuery = new QueryDescription().WithAll<Employee>();
        int employeeCount = 0;
        world.Query(in employeeQuery, (ref Employee e) => employeeCount++);
        Assert.Equal(1, employeeCount);

        // One application accepted, one rejected
        var appQuery = new QueryDescription().WithAll<JobApplication>();
        int accepted = 0, rejected = 0;
        world.Query(in appQuery, (ref JobApplication app) =>
        {
            if (app.Status == ApplicationStatus.Accepted) accepted++;
            if (app.Status == ApplicationStatus.Rejected) rejected++;
        });
        Assert.Equal(1, accepted);
        Assert.Equal(1, rejected);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_ClosesFilledPosting()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, _, _, posting) = SetupPosting(world);
        world.Create(new OpenPosition(posting));
        AddSeeker(world);

        var system = new HiringSystem(world, index, 0);
        system.Update();
        system.Update();

        Assert.True(world.IsAlive(posting));
        Assert.True(world.Get<JobPosting>(posting).IsClosed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_DoesNotApplyWhenScoreTooLow()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        // Requirements that the seeker cannot match, and low salary
        var (_, _, _, posting) = SetupPosting(world, salary: 10m, requirements: Genelife.Enums.Skill.Rare);
        world.Create(new OpenPosition(posting));
        AddSeeker(world, skills: Genelife.Enums.Skill.None, desiredSalary: 100000m);

        var system = new HiringSystem(world, index, 0);
        system.Update();

        var query = new QueryDescription().WithAll<JobApplication>();
        int count = 0;
        world.Query(in query, (ref JobApplication app) => count++);
        Assert.Equal(0, count);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_AppliesForAnAbsentPlayerSeekerButNotAnOnlineOne()
    {
        var world = World.Create();
        var index = new EmploymentIndex();
        var (_, _, _, posting) = SetupPosting(world);
        world.Create(new OpenPosition(posting));

        var away = world.Create(
            new Alive(20),
            new JobSeeker(true, Genelife.Enums.Skill.None, Money.FromUnits(1000m)),
            new PlayerControlled("away"),
            new Absent(1));
        world.Create(
            new Alive(20),
            new JobSeeker(true, Genelife.Enums.Skill.None, Money.FromUnits(1000m)),
            new PlayerControlled("here"));

        var system = new HiringSystem(world, index, 0);
        system.Update();

        // Only the offline player's genos enters the NPC hiring pipeline; the online
        // player's genos applies through player intents instead.
        var applicants = new List<Entity>();
        world.Query(in new QueryDescription().WithAll<JobApplication>(),
            (ref JobApplication app) => applicants.Add(app.Applicant));
        Assert.Equal(away, Assert.Single(applicants));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_CapsRetainedResolvedApplications()
    {
        var world = World.Create();
        var index = new EmploymentIndex();

        // More resolved history than the cap allows — the leak shape: one entity
        // per seeker per cadence, all resolved, none destroyed.
        var over = HiringSystem.MaxResolvedApplications + 50;
        for (var i = 0; i < over; i++)
        {
            world.Create(new JobApplication(Entity.Null, Entity.Null, 0f, i)
            {
                Status = ApplicationStatus.Rejected
            });
        }

        var system = new HiringSystem(world, index, 0);
        system.Update();

        var count = 0;
        world.Query(in new QueryDescription().WithAll<JobApplication>(), (ref JobApplication app) => count++);
        Assert.Equal(HiringSystem.MaxResolvedApplications, count);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_KeepsNewestResolvedApplications()
    {
        var world = World.Create();
        var index = new EmploymentIndex();

        var over = HiringSystem.MaxResolvedApplications + 50;
        for (var i = 0; i < over; i++)
        {
            world.Create(new JobApplication(Entity.Null, Entity.Null, 0f, i)
            {
                // Oldest get the smallest tick and must be the ones dropped.
                CreatedTick = i,
                Status = ApplicationStatus.Accepted
            });
        }

        var system = new HiringSystem(world, index, 0);
        system.Update();

        var minRetainedTick = long.MaxValue;
        world.Query(in new QueryDescription().WithAll<JobApplication>(),
            (ref JobApplication app) => minRetainedTick = Math.Min(minRetainedTick, app.CreatedTick));

        Assert.Equal(50, minRetainedTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_NeverSweepsPendingApplications()
    {
        var world = World.Create();
        var index = new EmploymentIndex();

        var over = HiringSystem.MaxResolvedApplications + 50;
        for (var i = 0; i < over; i++)
        {
            world.Create(new JobApplication(Entity.Null, Entity.Null, 0f, i)
            {
                Status = ApplicationStatus.Rejected
            });
        }
        for (var i = 0; i < 10; i++)
            world.Create(new JobApplication(Entity.Null, Entity.Null, 0f, over + i));

        var system = new HiringSystem(world, index, 0);
        system.Update();

        var pending = 0;
        var total = 0;
        world.Query(in new QueryDescription().WithAll<JobApplication>(), (ref JobApplication app) =>
        {
            total++;
            if (app.Status == ApplicationStatus.Pending) pending++;
        });

        Assert.Equal(10, pending);
        Assert.Equal(HiringSystem.MaxResolvedApplications + 10, total);
    }
}