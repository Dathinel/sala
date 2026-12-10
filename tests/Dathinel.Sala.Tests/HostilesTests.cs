using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Dathinel.Sala.Tests.Entorno;

namespace Dathinel.Sala.Tests;

/// <summary>
/// Pruebas hostiles de la sala (docs/api.md §7): un par que no usa Dathinel.Sala sino dathinel-red a mano y manda lo
/// que quiere. Criterio: el anfitrión sigue, el estado no cambia y nada se aplica dos veces.
/// </summary>
public sealed class HostilesTests
{
    /// <summary>Un invitado crudo dentro de la sala de <paramref name="anf"/>, con los eventos que le llegan.</summary>
    private sealed class Crudo : IAsyncDisposable
    {
        public required ProcesoRed Red { get; init; }
        public ConcurrentQueue<JsonElement> Llegan { get; } = new();
        private readonly CancellationTokenSource _fin = new();
        private Task _lee = Task.CompletedTask;

        public static async Task<Crudo> EntrarAsync(Sala anf)
        {
            Crudo c = new() { Red = await ProcesoRed.AbrirAsync(RutaRed, default) };
            JsonObject p = Base(Identidad.Nueva(), Carpeta());
            p["alias"] = "Malo";
            p["billete"] = await anf.NuevoBilleteAsync(TimeSpan.FromMinutes(10));
            await c.Red.LlamarAsync("unirse", p);
            c._lee = Task.Run(async () =>
            {
                while (!c._fin.IsCancellationRequested)
                {
                    try
                    {
                        JsonElement r = await c.Red.LlamarAsync("recibir", new JsonObject(), c._fin.Token);
                        foreach (JsonElement ev in r.GetProperty("eventos").EnumerateArray()) c.Llegan.Enqueue(ev.Clone());
                    }
                    catch (Exception) { return; }
                }
            });
            return c;
        }

        public Task<JsonElement> MandarAsync(JsonObject m) => Red.LlamarAsync("enviar", new JsonObject { ["datos"] = m });

        /// <summary>A un destino concreto, reintentando mientras la cola de salida esté llena.</summary>
        public async Task MandarAAsync(JsonObject m, string a)
        {
            while (true)
            {
                try
                {
                    await Red.LlamarAsync("enviar", new JsonObject { ["datos"] = m.DeepClone(), ["a"] = new JsonArray(a) });
                    return;
                }
                catch (SalaException ex) when (ex.Codigo == "ocupado-red")
                {
                    await Task.Delay(20);
                }
            }
        }

        public IEnumerable<JsonElement> Mensajes(string type) => Llegan
            .Where(e => e.GetProperty("tipo").GetString() == "mensaje" && e.GetProperty("datos").GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("datos"));

        public bool Cerrada => Llegan.Any(e => e.GetProperty("tipo").GetString() == "cerrada");

        public async ValueTask DisposeAsync()
        {
            await _fin.CancelAsync();
            await Red.DisposeAsync();
            _fin.Dispose();
        }
    }

    private static JsonObject Carga(Guid id, int n) => new() { ["type"] = "carga", ["epoca"] = 1, ["id"] = id.ToString(), ["datos"] = new JsonObject { ["n"] = n } };

    [Fact]
    public async Task Una_carga_repetida_se_ordena_una_vez_y_se_contesta_igual()
    {
        int validadas = 0;
        await using Sala anf = await AnfitrionAsync((_, _, _) => { Interlocked.Increment(ref validadas); return ValueTask.FromResult(Veredicto.Si); });
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        Guid id = Guid.NewGuid();
        for (int i = 0; i < 5; i++) await malo.MandarAsync(Carga(id, 1));
        await HastaQue(() => malo.Mensajes("orden").Count() == 5, que: "cinco respuestas");
        Assert.Equal(1, validadas);
        Assert.Equal(1, anf.Seq);
        Assert.All(malo.Mensajes("orden"), o => Assert.Equal(1, o.GetProperty("seq").GetInt64()));
    }

    [Fact]
    public async Task Cargas_por_encima_del_ritmo_se_rechazan_y_seguir_asi_expulsa()
    {
        await using Sala anf = await AnfitrionAsync();
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        // 80/s en tandas de 8 cada 100 ms, mandadas a la vez: cuatro veces el ritmo de la sala (20/s) y menos que el
        // del transporte (100/s). En serie, en la CI de Windows cada llamada tardaba tanto que no se pasaba del doble.
        using PeriodicTimer reloj = new(TimeSpan.FromMilliseconds(100));
        DateTime inicio = DateTime.UtcNow, fin = inicio.AddSeconds(20);
        int n = 0;
        while (DateTime.UtcNow < fin && !malo.Cerrada && await reloj.WaitForNextTickAsync())
        {
            try
            {
                await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => malo.MandarAsync(Carga(Guid.NewGuid(), Interlocked.Increment(ref n)))));
            }
            catch (SalaException) { break; }
        }
        await HastaQue(() => malo.Cerrada, segundos: 30, que: "expulsado");
        Assert.Contains(malo.Mensajes("rechazado"), r => r.GetProperty("motivo").GetString() == "ritmo");
        // 40 de ráfaga y 20/s mientras tardó en expulsar (en el corredor lento de Windows, más de 10 s).
        double s = (DateTime.UtcNow - inicio).TotalSeconds;
        Assert.True(anf.Seq >= 40 && anf.Seq < 40 + 20 * s + 20, $"seq {anf.Seq} en {s:F1} s");
        Assert.DoesNotContain(anf.Miembros, m => m.Alias == "Malo");

        // El anfitrión sigue sirviendo a otros.
        await using Sala luis = await Sala.UnirseAsync(Identidad.Nueva(), Opciones("Luis"), await anf.NuevoBilleteAsync(TimeSpan.FromMinutes(10)));
        TaskCompletionSource ok = new();
        luis.Ordenada += _ => ok.TrySetResult();
        await luis.EnviarAsync(Json("""{"sigue":true}"""));
        await ok.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Una_carga_de_mas_de_900_KiB_de_un_par_se_rechaza()
    {
        await using Sala anf = await AnfitrionAsync();
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        JsonObject c = Carga(Guid.NewGuid(), 0);
        c["datos"] = new JsonObject { ["x"] = new string('a', 920 * 1024) };
        await malo.MandarAsync(c);
        await HastaQue(() => malo.Mensajes("rechazado").Any(), que: "rechazo");
        Assert.Equal("grande", malo.Mensajes("rechazado").Single().GetProperty("motivo").GetString());
        Assert.Equal(0, anf.Seq);
    }

    [Fact]
    public async Task Mensajes_mal_formados_se_descartan_sin_tumbar_al_anfitrion()
    {
        await using Sala anf = await AnfitrionAsync();
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        JsonObject[] basura =
        [
            new() { ["type"] = "carga" },
            new() { ["type"] = "carga", ["id"] = "no-es-guid", ["datos"] = new JsonObject() },
            new() { ["type"] = "carga", ["id"] = Guid.NewGuid().ToString(), ["datos"] = "texto" },
            new() { ["type"] = "sincronizar", ["epoca"] = "uno" },
            new() { ["type"] = "orden", ["seq"] = 99, ["datos"] = new JsonObject() },
            new() { ["sin"] = "tipo" },
            new() { ["type"] = "directo", ["datos"] = 5 },
            new() { ["type"] = "carga", ["id"] = null, ["datos"] = new JsonObject() },
            new() { ["type"] = "carga", ["id"] = 123, ["datos"] = new JsonObject() },
            new() { ["type"] = null },
        ];
        foreach (JsonObject b in basura) await malo.MandarAsync(b);
        await malo.MandarAsync(Carga(Guid.NewGuid(), 7));
        await HastaQue(() => anf.Seq == 1, que: "la carga buena entra");
        Assert.Equal(1, anf.Seq);
    }

    [Fact]
    public async Task Quien_vuelve_de_muy_atras_recibe_desfasado()
    {
        await using Sala anf = await AnfitrionAsync(seq: 10);
        await using Crudo c = await Crudo.EntrarAsync(anf);
        await c.MandarAsync(new JsonObject { ["type"] = "sincronizar", ["epoca"] = 1, ["ultimoSeq"] = 0 });
        await HastaQue(() => c.Mensajes("desfasado").Any(), que: "desfasado");
        Assert.Equal(10, c.Mensajes("bienvenida").Single().GetProperty("seq").GetInt64());
    }

    [Fact]
    public async Task Un_anfitrion_hostil_con_epoca_vieja_no_cambia_nada()
    {
        // Anfitrión crudo que ancla al invitado y le contesta a mano.
        string idInv = Identidad.Nueva();
        string clavePublica;
        await using (ProcesoRed sonda = await ProcesoRed.AbrirAsync(RutaRed, default))
            clavePublica = (await sonda.LlamarAsync("abrir-sala", Base(idInv, Carpeta()))).GetProperty("clave").GetString()!;

        await using ProcesoRed hostil = await ProcesoRed.AbrirAsync(RutaRed, default);
        JsonObject p = Base(Identidad.Nueva(), Carpeta());
        p["anclados"] = new JsonArray(clavePublica);
        JsonElement abierto = await hostil.LlamarAsync("abrir-sala", p);
        string claveHostil = abierto.GetProperty("clave").GetString()!;
        string[] dirs = [.. abierto.GetProperty("direcciones").EnumerateArray().Select(d => d.GetString()!)];

        using CancellationTokenSource fin = new();
        Task responde = Task.Run(async () =>
        {
            while (!fin.IsCancellationRequested)
            {
                JsonElement r;
                try { r = await hostil.LlamarAsync("recibir", new JsonObject(), fin.Token); }
                catch (Exception) { return; }
                foreach (JsonElement ev in r.GetProperty("eventos").EnumerateArray())
                {
                    if (ev.GetProperty("tipo").GetString() != "mensaje") continue;
                    if (ev.GetProperty("datos").GetProperty("type").GetString() != "sincronizar") continue;
                    async Task M(JsonObject m) => await hostil.LlamarAsync("enviar", new JsonObject { ["datos"] = m });
                    await M(new JsonObject { ["type"] = "bienvenida", ["epoca"] = 5, ["seq"] = 0, ["miembros"] = new JsonArray(), ["reservas"] = new JsonArray() });
                    await M(new JsonObject { ["type"] = "orden", ["epoca"] = 4, ["seq"] = 1, ["id"] = Guid.NewGuid().ToString(), ["autor"] = claveHostil, ["datos"] = new JsonObject { ["viejo"] = true } });
                    await M(new JsonObject { ["type"] = "orden", ["epoca"] = 5, ["seq"] = 1, ["id"] = Guid.NewGuid().ToString(), ["autor"] = claveHostil, ["datos"] = new JsonObject { ["nuevo"] = true } });
                    await M(new JsonObject { ["type"] = "orden", ["epoca"] = 5, ["seq"] = 1, ["id"] = Guid.NewGuid().ToString(), ["autor"] = claveHostil, ["datos"] = new JsonObject { ["repetido"] = true } });
                }
            }
        });

        ConcurrentQueue<Ordenado> ordenadas = new();
        await using Sala inv = await Sala.UnirseAsync(idInv, Opciones("Luis"), anfitrion: claveHostil, direcciones: dirs,
            suscribir: s => s.Ordenada += o => ordenadas.Enqueue(o));
        await HastaQue(() => inv.Seq == 1, que: "la de época 5");
        await Task.Delay(300);
        Assert.Equal(5, inv.Epoca);
        Ordenado o = Assert.Single(ordenadas);
        Assert.True(o.Datos.TryGetProperty("nuevo", out _));
        await fin.CancelAsync();
    }

    /// <summary>
    /// Un anfitrión crudo que ancla a un invitado de verdad y, a cada <c>sincronizar</c>, le manda lo que diga
    /// <paramref name="guion"/>. Devuelve el invitado ya dentro.
    /// </summary>
    private static async Task<(Sala Invitado, ProcesoRed Hostil, CancellationTokenSource Fin)> AnfitrionHostilAsync(
        Func<string, Func<JsonObject, Task>, Task> guion, Action<Sala>? suscribir = null)
    {
        string idInv = Identidad.Nueva();
        string clavePublica;
        await using (ProcesoRed sonda = await ProcesoRed.AbrirAsync(RutaRed, default))
            clavePublica = (await sonda.LlamarAsync("abrir-sala", Base(idInv, Carpeta()))).GetProperty("clave").GetString()!;
        ProcesoRed hostil = await ProcesoRed.AbrirAsync(RutaRed, default);
        JsonObject p = Base(Identidad.Nueva(), Carpeta());
        p["anclados"] = new JsonArray(clavePublica);
        JsonElement abierto = await hostil.LlamarAsync("abrir-sala", p);
        string claveHostil = abierto.GetProperty("clave").GetString()!;
        string[] dirs = [.. abierto.GetProperty("direcciones").EnumerateArray().Select(d => d.GetString()!)];
        CancellationTokenSource fin = new();
        _ = Task.Run(async () =>
        {
            while (!fin.IsCancellationRequested)
            {
                JsonElement r;
                try { r = await hostil.LlamarAsync("recibir", new JsonObject(), fin.Token); }
                catch (Exception) { return; }
                foreach (JsonElement ev in r.GetProperty("eventos").EnumerateArray())
                {
                    if (ev.GetProperty("tipo").GetString() != "mensaje" || ev.GetProperty("datos").GetProperty("type").GetString() != "sincronizar") continue;
                    await guion(claveHostil, m => hostil.LlamarAsync("enviar", new JsonObject { ["datos"] = m }));
                }
            }
        });
        Sala inv = await Sala.UnirseAsync(idInv, Opciones("Luis"), anfitrion: claveHostil, direcciones: dirs, suscribir: suscribir);
        return (inv, hostil, fin);
    }

    private static JsonObject Bienvenida(long epoca, string clave, string rol = "editar") => new()
    {
        ["type"] = "bienvenida",
        ["epoca"] = epoca,
        ["seq"] = 0,
        ["reservas"] = new JsonArray(),
        ["miembros"] = new JsonArray(new JsonObject { ["clave"] = clave, ["alias"] = "Ana", ["rol"] = rol }),
    };

    [Fact]
    public async Task Un_orden_o_una_bienvenida_mal_formados_de_un_anfitrion_no_cambian_nada()
    {
        int vez = 0;
        ConcurrentQueue<Ordenado> ordenadas = new();
        var (inv, hostil, fin) = await AnfitrionHostilAsync(async (clave, M) =>
        {
            if (Interlocked.Increment(ref vez) > 1) return;
            await M(Bienvenida(1, clave));
            // seq siguiente e id inválido: antes consumía la secuencia sin avisar.
            await M(new JsonObject { ["type"] = "orden", ["epoca"] = 1, ["seq"] = 1, ["id"] = "no-es-guid", ["autor"] = clave, ["datos"] = new JsonObject() });
            // Un rol que no existe con época nueva: antes cambiaba la época y vaciaba los miembros.
            await M(Bienvenida(7, clave, rol: "admin"));
            await M(new JsonObject { ["type"] = "miembros", ["epoca"] = 1, ["miembros"] = new JsonArray(new JsonObject { ["clave"] = "corta", ["alias"] = "x", ["rol"] = "editar" }) });
            await M(new JsonObject { ["type"] = "orden", ["epoca"] = 1, ["seq"] = 1, ["id"] = Guid.NewGuid().ToString(), ["autor"] = clave, ["datos"] = new JsonObject { ["bueno"] = true } });
        }, s => s.Ordenada += o => ordenadas.Enqueue(o));
        await using Sala _i = inv;
        await using ProcesoRed _h = hostil;
        using CancellationTokenSource _f = fin;
        await HastaQue(() => inv.Seq == 1, que: "el orden bueno");
        Assert.Equal(1, inv.Epoca);
        Assert.True(Assert.Single(ordenadas).Datos.GetProperty("bueno").GetBoolean());
        Assert.Single(inv.Miembros);
        await fin.CancelAsync();
    }

    [Fact]
    public async Task Un_anfitrion_no_cuela_directos_presencias_ni_reservas_fuera_de_limite()
    {
        ConcurrentQueue<string> llegan = new();
        var (inv, hostil, fin) = await AnfitrionHostilAsync(async (clave, M) =>
        {
            await M(Bienvenida(1, clave));
            await M(new JsonObject { ["type"] = "directo", ["epoca"] = 1, ["datos"] = new JsonObject { ["x"] = new string('a', 920 * 1024) } });
            await M(new JsonObject { ["type"] = "presencia", ["epoca"] = 1, ["de"] = clave, ["datos"] = new JsonObject { ["x"] = new string('a', 5000) } });
            await M(new JsonObject { ["type"] = "reserva", ["epoca"] = 1, ["clave"] = "pista:a\n", ["de"] = clave });
            await M(new JsonObject { ["type"] = "directo", ["epoca"] = 1, ["datos"] = new JsonObject { ["fin"] = true } });
        }, s =>
        {
            s.DirectoRecibido += d => llegan.Enqueue(d.Datos.TryGetProperty("fin", out _) ? "fin" : "grande");
            s.PresenciaRecibida += (_, _) => llegan.Enqueue("presencia");
            s.ReservaCambia += (_, _) => llegan.Enqueue("reserva");
        });
        await using Sala _i = inv;
        await using ProcesoRed _h = hostil;
        using CancellationTokenSource _f = fin;
        await HastaQue(() => llegan.Contains("fin"), que: "el directo bueno");
        Assert.Equal(["fin"], llegan);
        await fin.CancelAsync();
    }

    [Fact]
    public async Task Un_directo_de_mas_de_900_KiB_de_un_par_no_llega_a_la_app()
    {
        await using Sala anf = await AnfitrionAsync();
        ConcurrentQueue<Directo> llegan = new();
        anf.DirectoRecibido += d => llegan.Enqueue(d);
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        await malo.MandarAsync(new JsonObject { ["type"] = "directo", ["epoca"] = 1, ["datos"] = new JsonObject { ["x"] = new string('a', 920 * 1024) } });
        await malo.MandarAsync(new JsonObject { ["type"] = "directo", ["epoca"] = 1, ["datos"] = new JsonObject { ["fin"] = true } });
        await HastaQue(() => !llegan.IsEmpty, que: "el pequeño");
        await Task.Delay(300);
        Assert.True(Assert.Single(llegan).Datos.GetProperty("fin").GetBoolean());
    }

    [Fact]
    public async Task El_tamano_se_mide_como_sale_por_la_tuberia_y_no_como_llega()
    {
        // 160 000 «é» son 320 KB en UTF-8 pero 960 KB escapados, como salen por la tubería: pasa de 900 KiB.
        await using Sala anf = await AnfitrionAsync();
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        JsonObject c = Carga(Guid.NewGuid(), 0);
        c["datos"] = new JsonObject { ["x"] = new string('é', 160_000) };
        await malo.MandarAsync(c);
        await HastaQue(() => malo.Mensajes("rechazado").Any(), que: "rechazo");
        Assert.Equal("grande", malo.Mensajes("rechazado").Single().GetProperty("motivo").GetString());
        Assert.Equal(0, anf.Seq);
    }

    [Fact]
    public async Task La_cola_por_ordenar_tiene_tope_por_miembro_y_rechaza_lo_que_sobra()
    {
        TaskCompletionSource suelta = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Sala anf = await AnfitrionAsync(async (_, _, _) => { await suelta.Task; return Veredicto.Si; });
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        // 25 cargas de 850 KiB: 21 MB, más de los 16 MiB que caben en cola por miembro.
        for (int i = 0; i < 25; i++)
        {
            JsonObject c = Carga(Guid.NewGuid(), i);
            c["datos"] = new JsonObject { ["x"] = new string('a', 850 * 1024) };
            await malo.MandarAAsync(c, anf.Clave);
        }
        await HastaQue(() => malo.Mensajes("rechazado").Any(r => r.GetProperty("motivo").GetString() == "ocupado"), que: "ocupado");
        suelta.SetResult();
        await Task.Delay(500);
        int ocupados = malo.Mensajes("rechazado").Count(r => r.GetProperty("motivo").GetString() == "ocupado");
        await HastaQue(() => anf.Seq == 25 - ocupados, segundos: 30, que: "las que cupieron");
    }

    [Fact]
    public async Task Un_invitado_que_ve_un_anfitrion_de_epoca_menor_avisa_superada()
    {
        string idInv = Identidad.Nueva();
        string clavePublica;
        await using (ProcesoRed sonda = await ProcesoRed.AbrirAsync(RutaRed, default))
            clavePublica = (await sonda.LlamarAsync("abrir-sala", Base(idInv, Carpeta()))).GetProperty("clave").GetString()!;
        // Un anfitrión de verdad en la época 1; el invitado ya conoce la época 3 (otro anfitrión más nuevo).
        await using Sala viejo = await Sala.HospedarAsync(Identidad.Nueva(), Opciones("Ana"), [new Miembro(clavePublica, "Luis", Rol.Editar)], TodoVale);
        ConcurrentQueue<long> superada = new();
        SalaException e = await Assert.ThrowsAsync<SalaException>(() => Sala.UnirseAsync(idInv, Opciones("Luis"), anfitrion: viejo.Clave,
            direcciones: viejo.Direcciones, epoca: 3, suscribir: s => s.Superada += (ep, _) => superada.Enqueue(ep)));
        Assert.Equal("superada", e.Codigo);
        Assert.Equal([3L], superada);
    }

    [Fact]
    public async Task Un_anfitrion_que_recibe_una_epoca_mayor_o_la_misma_con_clave_menor_avisa_superada()
    {
        await using Sala anf = await AnfitrionAsync();
        ConcurrentQueue<(long, string)> superada = new();
        anf.Superada += (ep, quien) => superada.Enqueue((ep, quien));
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        // Solo cuenta quien se proclama a sí mismo: a igualdad de época gana la clave menor, y las claves salen al azar.
        string yo = anf.Miembros.Single(m => m.Alias == "Malo").Clave;
        await malo.MandarAsync(new JsonObject { ["type"] = "sincronizar", ["epoca"] = 1, ["ultimoSeq"] = 0, ["anfitrion"] = yo });
        await malo.MandarAsync(new JsonObject { ["type"] = "sincronizar", ["epoca"] = 2, ["ultimoSeq"] = 0, ["anfitrion"] = yo });
        await malo.MandarAsync(new JsonObject { ["type"] = "sincronizar", ["epoca"] = 3, ["ultimoSeq"] = 0 });
        (long, string)[] esperadas = string.CompareOrdinal(yo, anf.Clave) < 0 ? [(1L, yo), (2L, yo), (3L, yo)] : [(2L, yo), (3L, yo)];
        await HastaQue(() => superada.Count == esperadas.Length, que: "las superadas");
        Assert.Equal(esperadas, superada);
        Assert.True(anf.EsAnfitrion);
    }

    [Theory]
    [InlineData(Rol.Mirar, false)] // «solo mirar» no puede hospedar: su época no vale
    [InlineData(Rol.Editar, true)] // un editor que nombra a otro: nadie responde por ese anfitrión
    public async Task Una_epoca_mayor_de_quien_solo_mira_o_en_nombre_de_otro_no_supera_al_anfitrion(Rol rol, bool nombraAOtro)
    {
        await using Sala anf = await AnfitrionAsync(rol: rol);
        ConcurrentQueue<long> superada = new();
        anf.Superada += (ep, _) => superada.Enqueue(ep);
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        JsonObject m = new() { ["type"] = "sincronizar", ["epoca"] = 999, ["ultimoSeq"] = 0 };
        if (nombraAOtro) m["anfitrion"] = new string('0', 64);
        await malo.MandarAsync(m);
        // La bienvenida es la respuesta a ese mensaje: al llegar, el anfitrión ya lo atendió.
        await HastaQue(() => malo.Mensajes("bienvenida").Any(), que: "la bienvenida");
        Assert.Empty(superada);
        Assert.True(anf.EsAnfitrion);
        Assert.Equal(1, anf.Epoca);
    }

    [Fact]
    public async Task Una_inundacion_de_sincronizar_no_repone_a_la_vez_ni_llena_de_listas_a_los_demas()
    {
        await using Sala anf = await AnfitrionAsync();
        await using Crudo otro = await Crudo.EntrarAsync(anf);
        // Unos 2 MiB de historial: cada reposición desde 0 lo clona entero.
        string relleno = new('x', 256 << 10);
        for (int i = 0; i < 8; i++) await anf.EnviarAsync(Json($$"""{"n":{{i}},"relleno":"{{relleno}}"}"""));
        await HastaQue(() => anf.Seq == 8, que: "el historial");
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        await HastaQue(() => otro.Mensajes("miembros").Any(), que: "la lista con el segundo");
        await Task.Delay(300);
        int antes = otro.Mensajes("miembros").Count();

        // 200 de golpe: por debajo de la ráfaga del transporte (400), cien veces el ritmo de la sala (2/s, ráfaga 5).
        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => malo.MandarAsync(new JsonObject { ["type"] = "sincronizar", ["epoca"] = 1, ["ultimoSeq"] = 0 })));
        await Task.Delay(3000);

        Assert.Equal(1, anf.MaxReponiendo);
        Assert.InRange(malo.Mensajes("bienvenida").Count(), 1, 20);
        Assert.InRange(otro.Mensajes("miembros").Count() - antes, 0, 20);
        // Por encima del ritmo no se le expulsa (un invitado atrasado pide de más sin mala fe): se le anuncia el seq.
        Assert.False(malo.Cerrada);
        await HastaQue(() => malo.Mensajes("seq").Any(), que: "el anuncio del seq");
        // El anfitrión sigue ordenando lo de otro miembro.
        await otro.MandarAsync(Carga(Guid.NewGuid(), 1));
        await HastaQue(() => anf.Seq == 9, que: "la carga del otro");
    }

    [Fact]
    public async Task Al_anunciar_un_seq_que_no_tiene_el_invitado_pide_lo_que_le_falta()
    {
        int sincronizar = 0;
        var (inv, hostil, fin) = await AnfitrionHostilAsync(async (clave, M) =>
        {
            if (Interlocked.Increment(ref sincronizar) > 1) return;
            await M(Bienvenida(1, clave));
            // Como si el anfitrión se hubiera saltado el orden 1 por cola llena: solo anuncia el seq.
            await M(new JsonObject { ["type"] = "seq", ["epoca"] = 1, ["seq"] = 1 });
        });
        await using Sala _i = inv;
        await using ProcesoRed _h = hostil;
        using CancellationTokenSource _f = fin;
        await HastaQue(() => Volatile.Read(ref sincronizar) >= 2, que: "vuelve a sincronizar");
        await fin.CancelAsync();
    }

    [Fact]
    public async Task El_marco_mas_hondo_que_admite_la_red_llega_a_la_app_sin_romper_la_tuberia()
    {
        await using Sala anf = await AnfitrionAsync();
        await using Crudo malo = await Crudo.EntrarAsync(anf);
        // Carga de 27 niveles dentro del marco: 28, el máximo entre pares; con los 4 envoltorios locales, 32.
        string honda = "{\"a\":" + new string('[', 26) + new string(']', 26) + "}";
        JsonObject c = Carga(Guid.NewGuid(), 0);
        c["datos"] = JsonNode.Parse(honda);
        await malo.MandarAsync(c);
        await HastaQue(() => anf.Seq == 1, que: "entra");
        // Uno más ya no sale de su proceso: antes llegaba al anfitrión y le rompía la tubería local.
        JsonObject d = Carga(Guid.NewGuid(), 0);
        d["datos"] = JsonNode.Parse("{\"a\":" + new string('[', 27) + new string(']', 27) + "}");
        SalaException e = await Assert.ThrowsAsync<SalaException>(() => malo.MandarAsync(d));
        Assert.Equal("invalid-parameters", e.Codigo);
        await malo.MandarAsync(Carga(Guid.NewGuid(), 1));
        await HastaQue(() => anf.Seq == 2, que: "la sala sigue");
    }

    [Fact]
    public async Task Quien_se_va_esperando_aprobacion_retira_su_solicitud()
    {
        await using Sala anf = await Sala.HospedarAsync(Identidad.Nueva(), Opciones("Ana"), [], TodoVale);
        TaskCompletionSource<string> pide = new(), retira = new();
        anf.SolicitudRecibida += s => pide.TrySetResult(s.Clave);
        anf.SolicitudRetirada += c => retira.TrySetResult(c);
        using CancellationTokenSource corta = new();
        Task entra = Sala.UnirseAsync(Identidad.Nueva(), Opciones("Luis"), await anf.NuevoBilleteAsync(TimeSpan.FromMinutes(10)), ct: corta.Token);
        string clave = await pide.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await corta.CancelAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => entra);
        Assert.Equal(clave, await retira.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        // Ya no está esperando: aceptarla ahora no la deja entrar.
        SalaException e = await Assert.ThrowsAsync<SalaException>(() => anf.AceptarAsync(clave, Rol.Editar));
        Assert.Equal("desconocido", e.Codigo);
    }

    [Fact]
    public void La_cuota_deja_pasar_el_ritmo_rechaza_el_exceso_y_expulsa_si_sigue()
    {
        Sala.Cuota c = new();
        DateTime t = new(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc);
        // La ráfaga de 40 pasa entera, y después 20/s sostenidos también.
        for (int i = 0; i < 40; i++) Assert.Equal(Sala.Paso.Pasa, c.Tomar(t));
        for (int i = 0; i < 100; i++) Assert.Equal(Sala.Paso.Pasa, c.Tomar(t = t.AddMilliseconds(50)));
        // Al doble del ritmo: la mitad sale por ritmo y a los 3 s, expulsión.
        Sala.Paso ultimo = Sala.Paso.Pasa;
        int n = 0;
        while (ultimo != Sala.Paso.Expulsar && n++ < 1000) ultimo = c.Tomar(t = t.AddMilliseconds(25));
        Assert.Equal(Sala.Paso.Expulsar, ultimo);
        Assert.InRange(n * 25, 2900, 3200);
    }
}
