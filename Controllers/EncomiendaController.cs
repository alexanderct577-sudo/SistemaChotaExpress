using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using SistemaChotaExpress.Data;
using SistemaChotaExpress.Models;
using SistemaChotaExpress.Services;

namespace SistemaChotaExpress.Controllers
{
    [Authorize]
    public class EncomiendaController : Controller
    {
        private readonly AppDbContext _context;

        public EncomiendaController(AppDbContext context)
        {
            _context = context;
        }

        [HttpGet]
        public async Task<IActionResult> Index(string? buscar, string? estado)
        {
            try
            {
                var query = _context.Encomiendas
                    .Include(e => e.ObjetoRuta)
                    .Include(e => e.UsuarioRegistro)
                    .AsQueryable();

                if (!User.IsInRole("Gerente"))
                {
                    var usuarioActual = await ObtenerUsuarioActualAsync();
                    if (usuarioActual != null)
                    {
                        var agencia = (usuarioActual.AgenciaAsignada ?? "").Trim().ToLower();
                        query = query.Where(e =>
                            e.Id_Usuario == usuarioActual.Id_Usuario ||
                            (!string.IsNullOrEmpty(agencia) &&
                             ((e.OficinaActual != null && e.OficinaActual.ToLower() == agencia) ||
                              (e.ObjetoRuta != null && e.ObjetoRuta.Destino.ToLower() == agencia))));
                    }
                }

                if (!string.IsNullOrWhiteSpace(buscar))
                {
                    buscar = buscar.Trim().ToLower();
                    query = query.Where(e =>
                        e.CodigoSeguimiento.ToLower().Contains(buscar) ||
                        e.NombreRemitente.ToLower().Contains(buscar) ||
                        e.NombreDestinatario.ToLower().Contains(buscar) ||
                        (e.DniDestinatario != null && e.DniDestinatario.Contains(buscar)) ||
                        (e.DniRemitente != null && e.DniRemitente.Contains(buscar)));
                }

                if (!string.IsNullOrWhiteSpace(estado) && estado != "Todos")
                    query = query.Where(e => e.Estado == estado);

                var lista = await query.OrderByDescending(e => e.FechaRegistro).ToListAsync();

                ViewBag.Buscar = buscar;
                ViewBag.EstadoFiltro = estado ?? "Todos";
                return View(lista);
            }
            catch (Exception ex)
            {
                TempData["Error"] = "No se pudieron cargar las encomiendas: " + ex.Message;
                ViewBag.Buscar = buscar;
                ViewBag.EstadoFiltro = estado ?? "Todos";
                return View(new List<Encomienda>());
            }
        }

        [HttpGet]
        public async Task<IActionResult> Escaneo(string? codigo = null, string? modo = null)
        {
            var usuarioActual = await ObtenerUsuarioActualAsync();
            var lugares = GeneradorViajesService.LugaresOficiales.OrderBy(l => l).ToList();

            ViewBag.Lugares = lugares;
            ViewBag.AgenciaUsuario = usuarioActual?.AgenciaAsignada ?? "";
            ViewBag.CodigoInicial = codigo ?? "";
            ViewBag.ModoInicial = string.Equals(modo, "entregar", StringComparison.OrdinalIgnoreCase) ? "entregar" : "oficina";

            var hoy = DateTime.UtcNow.AddHours(-5).Date;
            var recientes = await _context.Encomiendas
                .Include(e => e.ObjetoRuta)
                .Where(e => (e.FechaLlegadaOficina != null && e.FechaLlegadaOficina >= hoy) ||
                            (e.FechaEntrega != null && e.FechaEntrega >= hoy))
                .OrderByDescending(e => e.FechaEntrega ?? e.FechaLlegadaOficina)
                .Take(20)
                .ToListAsync();

            return View(recientes);
        }

        [HttpGet]
        public async Task<IActionResult> BuscarPorCodigoJson(string? codigo)
        {
            if (string.IsNullOrWhiteSpace(codigo))
                return Json(new { encontrado = false, mensaje = "Debe escanear o ingresar el código de la boleta." });

            var enc = await BuscarEncomiendaPorCodigoAsync(codigo);
            if (enc == null)
                return Json(new { encontrado = false, mensaje = $"No se encontró ninguna encomienda para el código '{codigo.Trim()}'." });

            return Json(new { encontrado = true, encomienda = MapearEncomiendaJson(enc) });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RegistrarLlegadaOficina(string codigo, string? oficina)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(codigo))
                    return Json(new { exito = false, mensaje = "Debe escanear el código de barras de la boleta." });

                var enc = await BuscarEncomiendaPorCodigoAsync(codigo);
                if (enc == null)
                    return Json(new { exito = false, mensaje = $"No se encontró ninguna encomienda con el código '{codigo.Trim()}'." });

                if (enc.Estado == "Anulado")
                    return Json(new { exito = false, mensaje = $"La encomienda {enc.CodigoSeguimiento} está anulada.", encomienda = MapearEncomiendaJson(enc) });

                if (enc.Estado == "Entregado")
                    return Json(new { exito = false, mensaje = $"La encomienda {enc.CodigoSeguimiento} ya fue entregada al destinatario.", encomienda = MapearEncomiendaJson(enc) });

                var usuarioActual = await ObtenerUsuarioActualAsync();
                string oficinaFinal = !string.IsNullOrWhiteSpace(oficina)
                    ? oficina.Trim()
                    : (!string.IsNullOrWhiteSpace(usuarioActual?.AgenciaAsignada)
                        ? usuarioActual.AgenciaAsignada.Trim()
                        : (enc.ObjetoRuta?.Destino ?? ""));

                if (string.IsNullOrWhiteSpace(oficinaFinal))
                    return Json(new { exito = false, mensaje = "Debe seleccionar la oficina donde se recibe el paquete." });

                enc.OficinaActual = oficinaFinal;
                enc.FechaLlegadaOficina = DateTime.UtcNow.AddHours(-5);
                enc.Estado = "En oficina";

                await _context.SaveChangesAsync();

                return Json(new
                {
                    exito = true,
                    mensaje = $"Paquete {enc.CodigoSeguimiento} ({enc.NumeroComprobante}) registrado en oficina {enc.OficinaActual}.",
                    encomienda = MapearEncomiendaJson(enc)
                });
            }
            catch (Exception ex)
            {
                return Json(new { exito = false, mensaje = "Error al registrar llegada a oficina: " + ex.Message });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EntregarConEscaneo(string codigo, string? dniEscaneado)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(codigo))
                    return Json(new { exito = false, mensaje = "Primero debe escanear el código de barras de la boleta/encomienda." });

                var enc = await BuscarEncomiendaPorCodigoAsync(codigo);
                if (enc == null)
                    return Json(new { exito = false, mensaje = $"No se encontró ninguna encomienda con el código '{codigo.Trim()}'." });

                var validacion = ValidarDniEntrega(enc, dniEscaneado);
                if (!validacion.Valido)
                {
                    return Json(new
                    {
                        exito = false,
                        dniIncorrecto = true,
                        mensaje = validacion.MensajeError,
                        encomienda = MapearEncomiendaJson(enc)
                    });
                }

                enc.Estado = "Entregado";
                enc.FechaEntrega = DateTime.UtcNow.AddHours(-5);
                enc.DniQuienRecibe = validacion.DocumentoVerificado;

                await _context.SaveChangesAsync();

                return Json(new
                {
                    exito = true,
                    mensaje = $"¡Entrega confirmada! Encomienda {enc.CodigoSeguimiento} entregada con DNI verificado {enc.DniQuienRecibe}.",
                    encomienda = MapearEncomiendaJson(enc)
                });
            }
            catch (Exception ex)
            {
                return Json(new { exito = false, mensaje = "Error al confirmar entrega: " + ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> Registrar()
        {
            ViewBag.Lugares = GeneradorViajesService.LugaresOficiales.OrderBy(l => l).ToList();
            var totalCount = await _context.Encomiendas.CountAsync();
            ViewBag.SiguienteNumero = totalCount + 1;

            var usuarioActual = await ObtenerUsuarioActualAsync();
            ViewBag.OrigenFijo = usuarioActual?.AgenciaAsignada;

            try
            {
                ViewBag.Conductores = await _context.Buses
                    .Where(b => !string.IsNullOrWhiteSpace(b.NombreConductor))
                    .Select(b => b.NombreConductor!)
                    .Distinct()
                    .ToListAsync();
            }
            catch
            {
                ViewBag.Conductores = new List<string>();
            }

            try
            {
                var rutas = await _context.Rutas
                    .Where(r => r.Origen.ToLower() != r.Destino.ToLower())
                    .OrderBy(r => r.Origen)
                    .ToListAsync();
                ViewBag.Rutas = new SelectList(rutas, "Id_Ruta", "NombreRuta");
            }
            catch
            {
                ViewBag.Rutas = new SelectList(new List<Ruta>(), "Id_Ruta", "NombreRuta");
            }

            return View(new Encomienda { Estado = "Registrado" });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Registrar(Encomienda modelo, string? origenRuta, string? destinoRuta, string? tipoComprobante)
        {
            try
            {
                var usuarioPost = await ObtenerUsuarioActualAsync();
                if (!string.IsNullOrWhiteSpace(usuarioPost?.AgenciaAsignada))
                {
                    origenRuta = usuarioPost.AgenciaAsignada;
                }
                ViewBag.OrigenFijo = usuarioPost?.AgenciaAsignada;

                if (!string.IsNullOrWhiteSpace(origenRuta) && !string.IsNullOrWhiteSpace(destinoRuta) && !origenRuta.Equals(destinoRuta, StringComparison.OrdinalIgnoreCase))
                {
                    var rutaMatch = await _context.Rutas.FirstOrDefaultAsync(r =>
                        r.Origen.ToLower() == origenRuta.Trim().ToLower() &&
                        r.Destino.ToLower() == destinoRuta.Trim().ToLower());

                    if (rutaMatch == null)
                    {
                        rutaMatch = new Ruta
                        {
                            Origen = origenRuta.Trim(),
                            Destino = destinoRuta.Trim(),
                            DuracionHoras = 2.0
                        };
                        _context.Rutas.Add(rutaMatch);
                        await _context.SaveChangesAsync();
                    }
                    modelo.Id_Ruta = rutaMatch.Id_Ruta;
                }

                ModelState.Remove("CodigoSeguimiento");
                ModelState.Remove("Estado");
                ModelState.Remove("ObjetoRuta");
                ModelState.Remove("UsuarioRegistro");

                if (!ModelState.IsValid)
                {
                    ViewBag.Lugares = GeneradorViajesService.LugaresOficiales.OrderBy(l => l).ToList();
                    var rutas = await _context.Rutas
                        .Where(r => r.Origen.ToLower() != r.Destino.ToLower())
                        .OrderBy(r => r.Origen).ToListAsync();
                    ViewBag.Rutas = new SelectList(rutas, "Id_Ruta", "NombreRuta", modelo.Id_Ruta);
                    var countActual = await _context.Encomiendas.CountAsync();
                    ViewBag.SiguienteNumero = countActual + 1;
                    return View(modelo);
                }

                var totalEncomiendas = await _context.Encomiendas.CountAsync();
                int siguienteNumero = totalEncomiendas + 1;
                modelo.CodigoSeguimiento = $"ENC-{siguienteNumero:D4}";

                if (string.IsNullOrWhiteSpace(modelo.ClaveEnvio))
                {
                    modelo.ClaveEnvio = new Random().Next(1000, 9999).ToString();
                }

                if (string.IsNullOrWhiteSpace(modelo.MetodoPago))
                {
                    modelo.MetodoPago = "Efectivo";
                }

                if (modelo.CantidadPaquetes < 1)
                {
                    modelo.CantidadPaquetes = 1;
                }

                string compTag = !string.IsNullOrWhiteSpace(tipoComprobante) ? tipoComprobante : (!string.IsNullOrWhiteSpace(modelo.RucRemitente) ? "Factura" : "Boleta");
                string obsOriginal = modelo.Observaciones ?? "";
                modelo.Observaciones = $"[COMPROBANTE:{compTag}] {obsOriginal}".Trim();

                modelo.FechaRegistro = DateTime.UtcNow.AddHours(-5);
                if (!string.IsNullOrWhiteSpace(origenRuta))
                {
                    modelo.OficinaActual = origenRuta.Trim();
                }

                if (usuarioPost != null)
                    modelo.Id_Usuario = usuarioPost.Id_Usuario;

                _context.Encomiendas.Add(modelo);
                await _context.SaveChangesAsync();

                TempData["Exito"] = $"¡Encomienda N° {siguienteNumero} registrada con éxito! Comprobante emitido: {compTag} ({modelo.NumeroComprobante}).";
                return RedirectToAction("Ticket", new { id = modelo.Id_Encomienda, nuevo = true });
            }
            catch (Exception ex)
            {
                ModelState.AddModelError("", "Error al registrar la encomienda: " + ex.Message);
                ViewBag.Lugares = GeneradorViajesService.LugaresOficiales.OrderBy(l => l).ToList();
                var countActual = await _context.Encomiendas.CountAsync();
                ViewBag.SiguienteNumero = countActual + 1;
                try
                {
                    var rutas = await _context.Rutas
                        .Where(r => r.Origen.ToLower() != r.Destino.ToLower())
                        .OrderBy(r => r.Origen).ToListAsync();
                    ViewBag.Rutas = new SelectList(rutas, "Id_Ruta", "NombreRuta", modelo.Id_Ruta);
                }
                catch
                {
                    ViewBag.Rutas = new SelectList(new List<Ruta>(), "Id_Ruta", "NombreRuta");
                }
                return View(modelo);
            }
        }

        [HttpGet]
        public async Task<IActionResult> Detalle(int id)
        {
            try
            {
                var enc = await _context.Encomiendas
                    .Include(e => e.ObjetoRuta)
                    .Include(e => e.UsuarioRegistro)
                    .FirstOrDefaultAsync(e => e.Id_Encomienda == id);

                if (enc == null) return NotFound();

                if (!await UsuarioPuedeOperarEncomiendaAsync(enc))
                    return Forbid();

                return View(enc);
            }
            catch (Exception ex)
            {
                TempData["Error"] = "Error al cargar el detalle: " + ex.Message;
                return RedirectToAction("Index");
            }
        }

        [HttpGet]
        public async Task<IActionResult> Ticket(int id, string formato = "termal", bool nuevo = false)
        {
            try
            {
                var enc = await _context.Encomiendas
                    .Include(e => e.ObjetoRuta)
                    .Include(e => e.UsuarioRegistro)
                    .FirstOrDefaultAsync(e => e.Id_Encomienda == id);

                if (enc == null) return NotFound();

                ViewBag.Formato = formato;
                ViewBag.EsNuevo = nuevo;
                return View(enc);
            }
            catch (Exception ex)
            {
                TempData["Error"] = "Error al generar comprobante: " + ex.Message;
                return RedirectToAction("Index");
            }
        }

        [HttpGet]
        public async Task<IActionResult> Editar(int id)
        {
            try
            {
                var enc = await _context.Encomiendas
                    .Include(e => e.ObjetoRuta)
                    .FirstOrDefaultAsync(e => e.Id_Encomienda == id);
                if (enc == null) return NotFound();

                if (enc.Estado != "Registrado")
                {
                    TempData["Error"] = "Solo se pueden editar encomiendas en estado 'Registrado'.";
                    return RedirectToAction("Detalle", new { id });
                }

                if (!await UsuarioPuedeOperarEncomiendaAsync(enc))
                    return Forbid();

                ViewBag.Lugares = GeneradorViajesService.LugaresOficiales.OrderBy(l => l).ToList();
                try
                {
                    ViewBag.Conductores = await _context.Buses
                        .Where(b => !string.IsNullOrWhiteSpace(b.NombreConductor))
                        .Select(b => b.NombreConductor!)
                        .Distinct()
                        .ToListAsync();
                }
                catch
                {
                    ViewBag.Conductores = new List<string>();
                }
                var rutas = await _context.Rutas
                    .Where(r => r.Origen.ToLower() != r.Destino.ToLower())
                    .OrderBy(r => r.Origen).ToListAsync();
                ViewBag.Rutas = new SelectList(rutas, "Id_Ruta", "NombreRuta", enc.Id_Ruta);
                return View(enc);
            }
            catch (Exception ex)
            {
                TempData["Error"] = "Error al cargar la encomienda: " + ex.Message;
                return RedirectToAction("Index");
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Editar(int id, Encomienda modelo, string? origenRuta, string? destinoRuta)
        {
            if (id != modelo.Id_Encomienda)
                return BadRequest();

            try
            {
                var enc = await _context.Encomiendas.FindAsync(id);
                if (enc == null) return NotFound();

                if (enc.Estado != "Registrado")
                {
                    TempData["Error"] = "Solo se pueden editar encomiendas en estado 'Registrado'.";
                    return RedirectToAction("Detalle", new { id });
                }

                if (!string.IsNullOrWhiteSpace(origenRuta) && !string.IsNullOrWhiteSpace(destinoRuta) && !origenRuta.Equals(destinoRuta, StringComparison.OrdinalIgnoreCase))
                {
                    var rutaMatch = await _context.Rutas.FirstOrDefaultAsync(r =>
                        r.Origen.ToLower() == origenRuta.Trim().ToLower() &&
                        r.Destino.ToLower() == destinoRuta.Trim().ToLower());

                    if (rutaMatch == null)
                    {
                        rutaMatch = new Ruta
                        {
                            Origen = origenRuta.Trim(),
                            Destino = destinoRuta.Trim(),
                            DuracionHoras = 2.0
                        };
                        _context.Rutas.Add(rutaMatch);
                        await _context.SaveChangesAsync();
                    }
                    enc.Id_Ruta = rutaMatch.Id_Ruta;
                }
                else if (modelo.Id_Ruta.HasValue)
                {
                    enc.Id_Ruta = modelo.Id_Ruta;
                }

                ModelState.Remove("CodigoSeguimiento");
                ModelState.Remove("Estado");
                ModelState.Remove("ObjetoRuta");
                ModelState.Remove("UsuarioRegistro");

                if (!ModelState.IsValid)
                {
                    ViewBag.Lugares = GeneradorViajesService.LugaresOficiales.OrderBy(l => l).ToList();
                    var rutas = await _context.Rutas
                        .Where(r => r.Origen.ToLower() != r.Destino.ToLower())
                        .OrderBy(r => r.Origen).ToListAsync();
                    ViewBag.Rutas = new SelectList(rutas, "Id_Ruta", "NombreRuta", modelo.Id_Ruta);
                    return View(modelo);
                }

                enc.NombreRemitente      = modelo.NombreRemitente;
                enc.DniRemitente         = modelo.DniRemitente;
                enc.TelefonoRemitente    = modelo.TelefonoRemitente;
                enc.NombreDestinatario   = modelo.NombreDestinatario;
                enc.DniDestinatario      = modelo.DniDestinatario;
                enc.TelefonoDestinatario = modelo.TelefonoDestinatario;
                enc.Descripcion          = modelo.Descripcion;
                enc.CantidadPaquetes     = modelo.CantidadPaquetes < 1 ? 1 : modelo.CantidadPaquetes;
                enc.PesoKg               = modelo.PesoKg;
                enc.PrecioEnvio          = modelo.PrecioEnvio;
                enc.Id_Ruta              = modelo.Id_Ruta;
                enc.TurnoSalida          = modelo.TurnoSalida;
                enc.NombreConductor      = modelo.NombreConductor;
                enc.Observaciones        = modelo.Observaciones;

                await _context.SaveChangesAsync();

                TempData["Exito"] = "Encomienda actualizada correctamente.";
                return RedirectToAction("Detalle", new { id });
            }
            catch (Exception ex)
            {
                ModelState.AddModelError("", "Error al actualizar la encomienda: " + ex.Message);
                var rutas = await _context.Rutas
                    .Where(r => r.Origen.ToLower() != r.Destino.ToLower())
                    .OrderBy(r => r.Origen).ToListAsync();
                ViewBag.Rutas = new SelectList(rutas, "Id_Ruta", "NombreRuta", modelo.Id_Ruta);
                return View(modelo);
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CambiarEstado(int id, string nuevoEstado, string? dniEscaneado = null)
        {
            try
            {
                var enc = await _context.Encomiendas
                    .Include(e => e.ObjetoRuta)
                    .FirstOrDefaultAsync(e => e.Id_Encomienda == id);
                if (enc == null) return NotFound();

                var estadosPermitidos = new[] { "Registrado", "En transito", "En oficina", "Entregado", "No reclamado", "Anulado" };
                if (!estadosPermitidos.Contains(nuevoEstado))
                {
                    TempData["Error"] = "Estado no válido.";
                    return RedirectToAction("Detalle", new { id });
                }

                if (!await UsuarioPuedeOperarEncomiendaAsync(enc))
                    return Forbid();

                if (nuevoEstado == "Entregado")
                {
                    var validacion = ValidarDniEntrega(enc, dniEscaneado);
                    if (!validacion.Valido)
                    {
                        TempData["Error"] = validacion.MensajeError;
                        return RedirectToAction("Escaneo", new { codigo = enc.CodigoSeguimiento, modo = "entregar" });
                    }
                    enc.DniQuienRecibe = validacion.DocumentoVerificado;
                    if (enc.FechaEntrega == null)
                        enc.FechaEntrega = DateTime.UtcNow.AddHours(-5);
                }
                else if (nuevoEstado == "En oficina")
                {
                    var usuarioActual = await ObtenerUsuarioActualAsync();
                    if (!string.IsNullOrWhiteSpace(usuarioActual?.AgenciaAsignada))
                        enc.OficinaActual = usuarioActual.AgenciaAsignada.Trim();
                    else if (!string.IsNullOrWhiteSpace(enc.ObjetoRuta?.Destino))
                        enc.OficinaActual = enc.ObjetoRuta.Destino;
                    enc.FechaLlegadaOficina = DateTime.UtcNow.AddHours(-5);
                }

                enc.Estado = nuevoEstado;
                await _context.SaveChangesAsync();

                TempData["Exito"] = $"Estado de {enc.CodigoSeguimiento} actualizado a '{nuevoEstado}'.";
                return RedirectToAction("Detalle", new { id });
            }
            catch (Exception ex)
            {
                TempData["Error"] = "Error al cambiar estado: " + ex.Message;
                return RedirectToAction("Detalle", new { id });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> MarcarEntregada(int id, string? dniEscaneado = null)
        {
            return await CambiarEstado(id, "Entregado", dniEscaneado);
        }

        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> Rastrear(string? codigo)
        {
            Encomienda? enc = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(codigo))
                {
                    enc = await BuscarEncomiendaPorCodigoAsync(codigo);

                    if (enc == null)
                        TempData["ErrorRastreo"] = $"No se encontró ninguna encomienda con el código '{codigo}'.";
                }
            }
            catch (Exception ex)
            {
                TempData["ErrorRastreo"] = "Ocurrió un error al buscar: " + ex.Message;
            }

            ViewBag.CodigoBuscado = codigo;
            return View(enc);
        }

        [HttpGet]
        public async Task<IActionResult> ManifiestoTurno(int? viajeId, string? origen, string? destino, DateTime? fecha, string? hora)
        {
            try
            {
                ViewBag.Lugares = GeneradorViajesService.LugaresOficiales.OrderBy(l => l).ToList();

                Viaje? viaje = null;
                DateTime fechaFiltro = (fecha ?? DateTime.Today).Date;
                string horaFiltro = string.IsNullOrWhiteSpace(hora) ? "08:00" : hora.Trim();
                string origenFiltro = string.IsNullOrWhiteSpace(origen) ? "Chota" : origen.Trim();
                string destinoFiltro = string.IsNullOrWhiteSpace(destino) ? "Cajamarca" : destino.Trim();

                if (viajeId.HasValue && viajeId.Value > 0)
                {
                    viaje = await _context.Viajes
                        .Include(v => v.ObjetoRuta)
                        .Include(v => v.ObjetoBus)
                        .FirstOrDefaultAsync(v => v.Id_Viaje == viajeId.Value);

                    if (viaje != null)
                    {
                        fechaFiltro = viaje.FechaHoraSalida.Date;
                        horaFiltro = viaje.FechaHoraSalida.ToString("HH:mm");
                        if (viaje.ObjetoRuta != null)
                        {
                            origenFiltro = viaje.ObjetoRuta.Origen;
                            destinoFiltro = viaje.ObjetoRuta.Destino;
                        }
                    }
                }
                else
                {
                    var viajesEncontrados = await _context.Viajes
                        .Include(v => v.ObjetoRuta)
                        .Include(v => v.ObjetoBus)
                        .Where(v => v.FechaHoraSalida.Date == fechaFiltro &&
                                    v.ObjetoRuta != null &&
                                    v.ObjetoRuta.Origen.ToLower() == origenFiltro.ToLower() &&
                                    v.ObjetoRuta.Destino.ToLower() == destinoFiltro.ToLower())
                        .ToListAsync();

                    viaje = viajesEncontrados.FirstOrDefault(v => v.FechaHoraSalida.ToString("HH:mm") == horaFiltro)
                            ?? viajesEncontrados.FirstOrDefault();
                }

                var query = _context.Encomiendas
                    .Include(e => e.UsuarioRegistro)
                    .Include(e => e.ObjetoRuta)
                    .AsQueryable();

                query = query.Where(e => e.FechaRegistro.Date == fechaFiltro);

                if (!string.IsNullOrWhiteSpace(horaFiltro))
                {
                    query = query.Where(e => e.TurnoSalida == horaFiltro);
                }

                if (!string.IsNullOrWhiteSpace(origenFiltro) && !string.IsNullOrWhiteSpace(destinoFiltro))
                {
                    query = query.Where(e => e.ObjetoRuta != null &&
                                             e.ObjetoRuta.Origen.ToLower() == origenFiltro.ToLower() &&
                                             e.ObjetoRuta.Destino.ToLower() == destinoFiltro.ToLower());
                }

                var encomiendas = await query.OrderBy(e => e.Id_Encomienda).ToListAsync();

                ViewBag.Viaje = viaje;
                ViewBag.FechaFiltro = fechaFiltro;
                ViewBag.HoraFiltro = horaFiltro;
                ViewBag.OrigenFiltro = origenFiltro;
                ViewBag.DestinoFiltro = destinoFiltro;

                return View(encomiendas);
            }
            catch (Exception ex)
            {
                TempData["Error"] = "Ocurrió un error al cargar el manifiesto de encomiendas: " + ex.Message;
                return RedirectToAction("Index");
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ActualizarConductorManifiesto(int? viajeId, string origen, string destino, string fecha, string hora, string nombreConductor)
        {
            try
            {
                DateTime dtFecha = DateTime.TryParse(fecha, out var f) ? f.Date : DateTime.Today;
                Viaje? viaje = null;

                if (viajeId.HasValue && viajeId.Value > 0)
                {
                    viaje = await _context.Viajes.FindAsync(viajeId.Value);
                }

                if (viaje == null)
                {
                    var ruta = await _context.Rutas.FirstOrDefaultAsync(r => r.Origen.ToLower() == origen.ToLower() && r.Destino.ToLower() == destino.ToLower());
                    if (ruta != null)
                    {
                        var viajesExistentes = await _context.Viajes
                            .Where(v => v.Id_Ruta == ruta.Id_Ruta && v.FechaHoraSalida.Date == dtFecha)
                            .ToListAsync();
                        viaje = viajesExistentes.FirstOrDefault(v => v.FechaHoraSalida.ToString("HH:mm") == hora);

                        if (viaje == null)
                        {
                            DateTime horaDt;
                            DateTime fechaHora = DateTime.TryParse(hora, out horaDt)
                                ? dtFecha.Add(horaDt.TimeOfDay)
                                : dtFecha.AddHours(8);

                            viaje = new Viaje
                            {
                                Id_Ruta = ruta.Id_Ruta,
                                FechaHoraSalida = fechaHora,
                                Precio = 30.00m,
                                Estado = "Programado"
                            };
                            _context.Viajes.Add(viaje);
                        }
                    }
                }

                if (viaje != null)
                {
                    viaje.NombreConductor = string.IsNullOrWhiteSpace(nombreConductor) ? null : nombreConductor.Trim().ToUpper();
                    await _context.SaveChangesAsync();
                    viajeId = viaje.Id_Viaje;
                    TempData["Exito"] = $"¡Conductor actualizado: {viaje.NombreConductor ?? "Sin asignar"}!";
                }
            }
            catch (Exception ex)
            {
                TempData["Error"] = "Error al actualizar conductor: " + ex.Message;
            }

            return RedirectToAction("ManifiestoTurno", new { viajeId, origen, destino, fecha, hora });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ActualizarPlacaManifiesto(int? viajeId, string origen, string destino, string fecha, string hora, string? placaVehiculo)
        {
            try
            {
                DateTime dtFecha = DateTime.TryParse(fecha, out var f) ? f.Date : DateTime.Today;
                Viaje? viaje = null;

                if (viajeId.HasValue && viajeId.Value > 0)
                {
                    viaje = await _context.Viajes.FindAsync(viajeId.Value);
                }

                if (viaje == null)
                {
                    var ruta = await _context.Rutas.FirstOrDefaultAsync(r => r.Origen.ToLower() == origen.ToLower() && r.Destino.ToLower() == destino.ToLower());
                    if (ruta != null)
                    {
                        var viajesExistentes = await _context.Viajes
                            .Where(v => v.Id_Ruta == ruta.Id_Ruta && v.FechaHoraSalida.Date == dtFecha)
                            .ToListAsync();
                        viaje = viajesExistentes.FirstOrDefault(v => v.FechaHoraSalida.ToString("HH:mm") == hora);

                        if (viaje == null)
                        {
                            DateTime horaDt;
                            DateTime fechaHora = DateTime.TryParse(hora, out horaDt)
                                ? dtFecha.Add(horaDt.TimeOfDay)
                                : dtFecha.AddHours(8);

                            viaje = new Viaje
                            {
                                Id_Ruta = ruta.Id_Ruta,
                                FechaHoraSalida = fechaHora,
                                Precio = 30.00m,
                                Estado = "Programado"
                            };
                            _context.Viajes.Add(viaje);
                        }
                    }
                }

                if (viaje != null)
                {
                    var placa = placaVehiculo?.Trim().ToUpper();
                    viaje.PlacaVehiculo = string.IsNullOrWhiteSpace(placa) ? null : placa;
                    await _context.SaveChangesAsync();
                    viajeId = viaje.Id_Viaje;
                    TempData["Exito"] = string.IsNullOrWhiteSpace(viaje.PlacaVehiculo)
                        ? "Placa del vehículo eliminada."
                        : $"¡Placa registrada: {viaje.PlacaVehiculo}!";
                }
            }
            catch (Exception ex)
            {
                TempData["Error"] = "Error al actualizar placa: " + ex.Message;
            }

            return RedirectToAction("ManifiestoTurno", new { viajeId, origen, destino, fecha, hora });
        }

        private async Task<Usuario?> ObtenerUsuarioActualAsync()
        {
            var emailActual = User.FindFirstValue(ClaimTypes.Email);
            var nombreActual = User.Identity?.Name;
            return await _context.Usuarios
                .FirstOrDefaultAsync(u => u.Email == emailActual || u.Name == nombreActual);
        }

        private async Task<bool> UsuarioPuedeOperarEncomiendaAsync(Encomienda enc)
        {
            if (User.IsInRole("Gerente")) return true;

            var usuarioActual = await ObtenerUsuarioActualAsync();
            if (usuarioActual == null || !enc.Id_Usuario.HasValue) return true;
            if (enc.Id_Usuario == usuarioActual.Id_Usuario) return true;

            var agencia = (usuarioActual.AgenciaAsignada ?? "").Trim();
            if (string.IsNullOrEmpty(agencia)) return false;

            return string.Equals(enc.OficinaActual, agencia, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(enc.ObjetoRuta?.Destino, agencia, StringComparison.OrdinalIgnoreCase);
        }

        private async Task<Encomienda?> BuscarEncomiendaPorCodigoAsync(string? codigo)
        {
            string limpio = NormalizarCodigoEscaneado(codigo);
            if (string.IsNullOrWhiteSpace(limpio)) return null;

            var enc = await _context.Encomiendas
                .Include(e => e.ObjetoRuta)
                .Include(e => e.UsuarioRegistro)
                .FirstOrDefaultAsync(e => e.CodigoSeguimiento.ToUpper() == limpio);

            if (enc != null) return enc;

            var matchComprobante = Regex.Match(limpio, @"^(B001|F001|TCK1)-0*(\d+)$");
            if (matchComprobante.Success && int.TryParse(matchComprobante.Groups[2].Value, out int idComp))
            {
                enc = await _context.Encomiendas
                    .Include(e => e.ObjetoRuta)
                    .Include(e => e.UsuarioRegistro)
                    .FirstOrDefaultAsync(e => e.Id_Encomienda == idComp);
                if (enc != null && enc.NumeroComprobante.Equals(limpio, StringComparison.OrdinalIgnoreCase))
                    return enc;
            }

            return null;
        }

        public static string NormalizarCodigoEscaneado(string? lectura)
        {
            if (string.IsNullOrWhiteSpace(lectura)) return string.Empty;

            string valor = lectura.Trim();
            var matchQuery = Regex.Match(valor, @"[?&]codigo=([^&\s]+)", RegexOptions.IgnoreCase);
            if (matchQuery.Success)
                valor = Uri.UnescapeDataString(matchQuery.Groups[1].Value);

            return valor.Trim().ToUpperInvariant();
        }

        public static string ExtraerDocumentoDesdeEscaneo(string? lectura)
        {
            if (string.IsNullOrWhiteSpace(lectura)) return string.Empty;

            string limpio = lectura.Trim();

            if (Regex.IsMatch(limpio, @"^\d{8}$") || Regex.IsMatch(limpio, @"^\d{11}$"))
                return limpio;

            if (limpio.Contains('<') || limpio.Contains('|') || limpio.Contains('\n') || limpio.Contains(' '))
            {
                var matchDni = Regex.Match(limpio, @"(?<!\d)(\d{8})(?!\d)");
                if (matchDni.Success)
                    return matchDni.Groups[1].Value;

                var matchRuc = Regex.Match(limpio, @"(?<!\d)(\d{11})(?!\d)");
                if (matchRuc.Success)
                    return matchRuc.Groups[1].Value;
            }

            return limpio.ToUpperInvariant();
        }

        public static (bool Valido, string DocumentoVerificado, string MensajeError) ValidarDniEntrega(Encomienda enc, string? lecturaDni)
        {
            if (enc.Estado == "Entregado")
                return (false, string.Empty, $"La encomienda {enc.CodigoSeguimiento} ya fue entregada anteriormente.");

            if (enc.Estado == "Anulado")
                return (false, string.Empty, $"La encomienda {enc.CodigoSeguimiento} está anulada y no se puede entregar.");

            string dniEsperado = (enc.DniDestinatario ?? "").Trim();
            string rucEsperado = (enc.RucDestinatario ?? "").Trim();

            if (string.IsNullOrEmpty(dniEsperado) && string.IsNullOrEmpty(rucEsperado))
                return (false, string.Empty, $"La encomienda {enc.CodigoSeguimiento} no tiene DNI o RUC de destinatario registrado para validar la entrega.");

            if (string.IsNullOrWhiteSpace(lecturaDni))
                return (false, string.Empty, "Debe escanear el DNI del destinatario para confirmar la entrega.");

            string docEscaneado = ExtraerDocumentoDesdeEscaneo(lecturaDni);
            string rawTrim = lecturaDni.Trim();

            if (!string.IsNullOrEmpty(dniEsperado) &&
                (string.Equals(docEscaneado, dniEsperado, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawTrim, dniEsperado, StringComparison.OrdinalIgnoreCase)))
            {
                return (true, dniEsperado, string.Empty);
            }

            if (!string.IsNullOrEmpty(rucEsperado) &&
                (string.Equals(docEscaneado, rucEsperado, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawTrim, rucEsperado, StringComparison.OrdinalIgnoreCase)))
            {
                return (true, rucEsperado, string.Empty);
            }

            return (false, string.Empty, $"DNI incorrecto: el documento escaneado ({docEscaneado}) no coincide con el destinatario registrado de {enc.CodigoSeguimiento}. Entrega rechazada.");
        }

        private static object MapearEncomiendaJson(Encomienda enc)
        {
            string docRegistrado = !string.IsNullOrWhiteSpace(enc.DniDestinatario)
                ? enc.DniDestinatario.Trim()
                : (enc.RucDestinatario?.Trim() ?? "");

            string dniEnmascarado = docRegistrado.Length >= 4
                ? new string('*', docRegistrado.Length - 3) + docRegistrado[^3..]
                : (string.IsNullOrEmpty(docRegistrado) ? "Sin DNI registrado" : "***");

            return new
            {
                id = enc.Id_Encomienda,
                codigoSeguimiento = enc.CodigoSeguimiento,
                numeroComprobante = enc.NumeroComprobante,
                tipoComprobante = enc.TipoComprobante,
                estado = enc.Estado,
                oficinaActual = enc.OficinaActual ?? "",
                fechaLlegadaOficina = enc.FechaLlegadaOficina?.ToString("dd/MM/yyyy HH:mm") ?? "",
                nombreRemitente = enc.NombreRemitente,
                nombreDestinatario = enc.NombreDestinatario,
                tieneDni = !string.IsNullOrEmpty(docRegistrado),
                dniEnmascarado,
                ruta = enc.ObjetoRuta != null ? $"{enc.ObjetoRuta.Origen} → {enc.ObjetoRuta.Destino}" : "-",
                origen = enc.ObjetoRuta?.Origen ?? "",
                destino = enc.ObjetoRuta?.Destino ?? "",
                descripcion = enc.Descripcion,
                cantidadPaquetes = enc.CantidadPaquetes,
                pesoKg = enc.PesoKg?.ToString("N1") ?? "-",
                precioEnvio = enc.PrecioEnvio.ToString("N2"),
                metodoPago = enc.MetodoPago ?? "Efectivo",
                claveEnvio = enc.ClaveEnvio ?? "-",
                fechaRegistro = enc.FechaRegistro.ToString("dd/MM/yyyy HH:mm"),
                fechaEntrega = enc.FechaEntrega?.ToString("dd/MM/yyyy HH:mm") ?? "",
                dniQuienRecibe = enc.DniQuienRecibe ?? ""
            };
        }
    }
}
