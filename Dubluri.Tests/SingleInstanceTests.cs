using Dubluri.Platform.Windows;
using Xunit;

namespace Dubluri.Tests;

/// <summary>O singura instanta: a doua nu primeste zavorul pana nu se elibereaza primul.</summary>
public sealed class SingleInstanceTests
{
    // nume propriu pentru teste: nu interfereaza cu aplicatia reala deschisa
    private static string TestName() => @"Local\Dubluri.Teste." + Guid.NewGuid().ToString("N");

    [Fact]
    public void A_doua_instanta_e_refuzata_cat_timp_prima_ruleaza()
    {
        string name = TestName();
        using var first = SingleInstance.TryAcquire(name: name);
        Assert.NotNull(first);

        // alt fir = ca alt proces din punctul de vedere al mutexului
        SingleInstance? second = null;
        var t = new Thread(() => second = SingleInstance.TryAcquire(name: name));
        t.Start();
        t.Join();
        Assert.Null(second);
    }

    [Fact]
    public void Dupa_inchiderea_primei_instante_a_doua_porneste()
    {
        string name = TestName();
        var first = SingleInstance.TryAcquire(name: name);
        Assert.NotNull(first);
        first!.Dispose();

        SingleInstance? second = null;
        var t = new Thread(() => { second = SingleInstance.TryAcquire(name: name); second?.Dispose(); });
        t.Start();
        t.Join();
        Assert.NotNull(second);
    }

    [Fact]
    public void Repornirea_asteapta_eliberarea()
    {
        string name = TestName();
        SingleInstance? second = null;
        var holder = new Thread(() =>
        {
            using var first = SingleInstance.TryAcquire(name: name);
            Thread.Sleep(700); // instanta veche inca se inchide
        });
        holder.Start();
        Thread.Sleep(150);
        var waiter = new Thread(() => { second = SingleInstance.TryAcquire(waitMs: 10000, name: name); second?.Dispose(); });
        waiter.Start();
        waiter.Join();
        holder.Join();
        Assert.NotNull(second);
    }

    [Fact]
    public void Instanta_inchisa_brusc_nu_blocheaza_urmatoarea_pornire()
    {
        string name = TestName();
        // un fir care ia zavorul si se termina fara sa-l elibereze (ca un crash)
        var crash = new Thread(() => { var m = new Mutex(false, name); m.WaitOne(); });
        crash.Start();
        crash.Join();

        SingleInstance? next = null;
        var t = new Thread(() => { next = SingleInstance.TryAcquire(name: name); next?.Dispose(); });
        t.Start();
        t.Join();
        Assert.NotNull(next);
    }
}
