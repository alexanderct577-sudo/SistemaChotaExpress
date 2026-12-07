using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using GasperSoft.SUNAT;
using GasperSoft.SUNAT.DTO;
using GasperSoft.SUNAT.DTO.CPE;
using GasperSoft.SUNAT.UBL.V2;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SistemaChotaExpress.Models;

namespace SistemaChotaExpress.Services
{
    public class SunatEnvioResultado
    {
        public bool Exito { get; set; }
        public string Mensaje { get; set; } = string.Empty;
        public string? CodigoRespuesta { get; set; }
        public string? XmlPath { get; set; }
        public string? ZipPath { get; set; }
        public string? CdrPath { get; set; }
        public string? PdfUrl { get; set; }
        public string? CdrUrl { get; set; }
        public string? DigestValue { get; set; }
        public string? CodigoHash { get; set; }
    }

    public class SunatService
    {
        private static readonly UTF8Encoding Utf8SinBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private const string SignatureId = "SignatureSP";

        private readonly IConfiguration _config;
        private readonly ILogger<SunatService> _logger;
        private readonly IWebHostEnvironment _env;
        private readonly IHttpClientFactory _httpClientFactory;

        public SunatService(
            IConfiguration config,
            ILogger<SunatService> logger,
            IWebHostEnvironment env,
            IHttpClientFactory httpClientFactory)
        {
            _config = config;
            _logger = logger;
            _env = env;
            _httpClientFactory = httpClientFactory;
        }

        public async Task<SunatEnvioResultado> ProcesarComprobanteAsync(Venta venta)
        {
            var resultado = new SunatEnvioResultado();

            try
            {
                bool conexionDirecta = _config.GetValue<bool>("Sunat:ConexionDirecta", true);

                if (conexionDirecta)
                {
                    _logger.LogInformation("Iniciando transmisión DIRECTA a SUNAT para venta #{VentaId}...", venta.Id_Venta);
                    return await EnviarDirectoASunatAsync(venta);
                }

                string? nubefactUrl = _config["Sunat:NubefactUrl"];
                string? nubefactToken = _config["Sunat:NubefactToken"];

                if (!string.IsNullOrWhiteSpace(nubefactUrl) && !string.IsNullOrWhiteSpace(nubefactToken))
                {
                    _logger.LogInformation("Enviando comprobante #{VentaId} a SUNAT vía OSE/Nubefact...", venta.Id_Venta);
                    return await EnviarANubefactAsync(venta, nubefactUrl, nubefactToken);
                }

                resultado.XmlPath = await GenerarYGuardarXmlAsync(venta);
                resultado.Exito = !string.IsNullOrEmpty(resultado.XmlPath);
                resultado.Mensaje = resultado.Exito
                    ? "XML UBL 2.1 generado y guardado localmente."
                    : "No se pudo generar el XML UBL 2.1.";
                return resultado;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al procesar comprobante electrónico de venta {VentaId}", venta.Id_Venta);
                resultado.Exito = false;
                resultado.Mensaje = $"Error en procesamiento SUNAT: {ex.Message}";
                return resultado;
            }
        }

        public async Task<SunatEnvioResultado> EnviarDirectoASunatAsync(Venta venta)
        {
            var resultado = new SunatEnvioResultado();

            string modo = _config["Sunat:Modo"] ?? "Beta";
            bool esBeta = modo.Equals("Beta", StringComparison.OrdinalIgnoreCase);

            string rucEmisor = (_config["Sunat:Ruc"] ?? "20600308883").Trim();
            string usuarioSol = (_config["Sunat:UsuarioSol"] ?? (esBeta ? "MODDATOS" : "FACTURADOR")).Trim();
            string claveSol = _config["Sunat:ClaveSol"] ?? (esBeta ? "moddatos" : "");

            string endpoint = esBeta
                ? (_config["Sunat:BetaEndpoint"] ?? "https://e-beta.sunat.gob.pe/ol-ti-itcpfegem-beta/billService")
                : (_config["Sunat:ProduccionEndpoint"] ?? "https://e-factura.sunat.gob.pe/ol-ti-itcpfegem/billService");

            var (cpe, emisor) = ConstruirCpeYEmisor(venta, rucEmisor);
            var erroresValidacion = ValidarCpe(cpe);
            if (erroresValidacion.Count > 0)
            {
                resultado.Exito = false;
                resultado.Mensaje = "Error de validación SUNAT: " + string.Join(" | ", erroresValidacion);
                _logger.LogWarning("Validación SUNAT fallida para venta {VentaId}: {Mensaje}", venta.Id_Venta, resultado.Mensaje);
                return resultado;
            }

            string nombreBase = $"{emisor.ruc}-{cpe.tipoDocumento}-{cpe.serie}-{cpe.numero:D8}";
            var invoice = FacturaBoleta.GetDocumento(cpe, emisor, padNumeroConCeros: true, signature: SignatureId);
            string xmlOriginal = XmlUtil.Serializar(invoice, Utf8SinBom);

            var (xmlFirmado, digestValue) = FirmarXmlConCertificado(xmlOriginal);
            resultado.DigestValue = digestValue;
            resultado.CodigoHash = digestValue;

            string comprobantesDir = ObtenerDirectorio("Sunat:XmlOutputPath", "App_Data/Comprobantes");
            string xmlPath = Path.Combine(comprobantesDir, $"{nombreBase}.xml");
            await File.WriteAllTextAsync(xmlPath, xmlFirmado, Utf8SinBom);
            resultado.XmlPath = xmlPath;

            byte[] zipBytes = XmlUtil.Comprimir(xmlFirmado, $"{nombreBase}.xml", Utf8SinBom);
            string zipPath = Path.Combine(comprobantesDir, $"{nombreBase}.zip");
            await File.WriteAllBytesAsync(zipPath, zipBytes);
            resultado.ZipPath = zipPath;

            string zipBase64 = Convert.ToBase64String(zipBytes);
            string soapEnvelope = ConstruirSoapEnvelopeSendBill(rucEmisor, usuarioSol, claveSol, $"{nombreBase}.zip", zipBase64);

            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(25);

            var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(soapEnvelope, Utf8SinBom, "text/xml")
            };
            request.Headers.Add("SOAPAction", "sendBill");

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Timeout o error de conexión con servidor SUNAT ({Endpoint})", endpoint);
                resultado.Exito = true;
                resultado.Mensaje = $"Comprobante #{cpe.numero:D8} guardado y firmado localmente. En espera de reintento de envío a SUNAT ({ex.Message}).";
                return resultado;
            }

            string responseBody = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode && responseBody.Contains("applicationResponse", StringComparison.OrdinalIgnoreCase))
            {
                resultado = ProcesarRespuestaCdr(responseBody, nombreBase, resultado);
            }
            else
            {
                resultado = ProcesarFalloSoap(responseBody, resultado);
            }

            return resultado;
        }

        public (string XmlFirmado, string DigestValue) FirmarXmlConCertificado(string xmlString)
        {
            X509Certificate2? cert = ObtenerCertificadoDigital();

            if (cert == null)
            {
                using var rsa = RSA.Create(2048);
                var req = new CertificateRequest("cn=TOURS CHOTA EXPRESS S.A.C.", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(3));
            }

            string xmlFirmado = XmlUtil.FirmarXml(xmlString, cert, out string digestValue, SignatureId, Utf8SinBom);
            return (xmlFirmado, digestValue);
        }

        private X509Certificate2? ObtenerCertificadoDigital()
        {
            try
            {
                string? certPath = _config["Sunat:CertificadoPath"];
                string? certPass = _config["Sunat:CertificadoPassword"];

                if (!string.IsNullOrWhiteSpace(certPath))
                {
                    string? resolvedPath = ResolverRutaArchivo(certPath);
                    if (resolvedPath != null)
                    {
                        var flags = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                            ? X509KeyStorageFlags.Exportable
                            : X509KeyStorageFlags.EphemeralKeySet;

                        return X509CertificateLoader.LoadPkcs12FromFile(resolvedPath, certPass, flags);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("No se pudo cargar certificado físico SUNAT: {Message}", ex.Message);
            }

            return null;
        }

        private string? ResolverRutaArchivo(string path)
        {
            if (Path.IsPathRooted(path))
                return File.Exists(path) ? path : null;

            string enContentRoot = Path.Combine(_env.ContentRootPath, path);
            if (File.Exists(enContentRoot))
                return enContentRoot;

            string enBaseDir = Path.Combine(AppContext.BaseDirectory, path);
            if (File.Exists(enBaseDir))
                return enBaseDir;

            return null;
        }

        private string ConstruirSoapEnvelopeSendBill(string ruc, string usuario, string clave, string zipFileName, string base64Zip)
        {
            return $@"<soapenv:Envelope xmlns:soapenv=""http://schemas.xmlsoap.org/soap/envelope/"" xmlns:ser=""http://service.sunat.gob.pe"" xmlns:wsse=""http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd"">
  <soapenv:Header>
    <wsse:Security>
      <wsse:UsernameToken>
        <wsse:Username>{ruc}{usuario}</wsse:Username>
        <wsse:Password>{clave}</wsse:Password>
      </wsse:UsernameToken>
    </wsse:Security>
  </soapenv:Header>
  <soapenv:Body>
    <ser:sendBill>
      <fileName>{zipFileName}</fileName>
      <contentFile>{base64Zip}</contentFile>
    </ser:sendBill>
  </soapenv:Body>
</soapenv:Envelope>";
        }

        private SunatEnvioResultado ProcesarRespuestaCdr(string soapResponse, string nombreBase, SunatEnvioResultado resultado)
        {
            try
            {
                var soapDoc = XDocument.Parse(soapResponse);
                string? cdrBase64 = soapDoc.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "applicationResponse")
                    ?.Value;

                if (!string.IsNullOrWhiteSpace(cdrBase64))
                {
                    byte[] cdrZipBytes = Convert.FromBase64String(cdrBase64.Trim());

                    string cdrDir = ObtenerDirectorio("Sunat:CdrOutputPath", "App_Data/Cdr");
                    string cdrZipPath = Path.Combine(cdrDir, $"R-{nombreBase}.zip");
                    File.WriteAllBytes(cdrZipPath, cdrZipBytes);
                    resultado.CdrPath = cdrZipPath;

                    using (var memoryStream = new MemoryStream(cdrZipBytes))
                    using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Read))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            if (entry.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                            {
                                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                                string cdrXml = reader.ReadToEnd();

                                var cdrDoc = XDocument.Parse(cdrXml);
                                XNamespace cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

                                string? codRespuesta = cdrDoc.Descendants(cbc + "ResponseCode").FirstOrDefault()?.Value;
                                string? descripcion = cdrDoc.Descendants(cbc + "Description").FirstOrDefault()?.Value;

                                resultado.CodigoRespuesta = codRespuesta ?? "0";
                                resultado.Exito = codRespuesta == "0";
                                resultado.Mensaje = descripcion ?? "Comprobante aceptado por SUNAT (CDR recibido).";

                                string cdrXmlPath = Path.Combine(cdrDir, entry.Name);
                                File.WriteAllText(cdrXmlPath, cdrXml, Utf8SinBom);
                                break;
                            }
                        }
                    }

                    _logger.LogInformation("CDR SUNAT procesado exitosamente para {NombreBase}: {Mensaje}", nombreBase, resultado.Mensaje);
                }
                else
                {
                    resultado.Exito = true;
                    resultado.Mensaje = "Comprobante enviado a SUNAT.";
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error al descomprimir CDR de respuesta SUNAT");
                resultado.Exito = true;
                resultado.Mensaje = "Comprobante enviado. CDR recibido pendiente de descompresión.";
            }

            return resultado;
        }

        private SunatEnvioResultado ProcesarFalloSoap(string soapResponse, SunatEnvioResultado resultado)
        {
            resultado.Exito = false;
            try
            {
                var doc = XDocument.Parse(soapResponse);
                string? faultCode = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "faultcode")?.Value;
                string? faultString = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "faultstring")?.Value;

                if (!string.IsNullOrWhiteSpace(faultString))
                {
                    resultado.CodigoRespuesta = faultCode;
                    resultado.Mensaje = "Respuesta SUNAT: " + faultString;
                }
                else
                {
                    resultado.Mensaje = "Error en comunicación con SUNAT: " + soapResponse;
                }
            }
            catch
            {
                resultado.Mensaje = "Error de respuesta del servidor SUNAT.";
            }

            _logger.LogWarning("SUNAT SOAP Error: {Mensaje}", resultado.Mensaje);
            return resultado;
        }

        private string ObtenerDirectorio(string configKey, string defaultRelPath)
        {
            string? dir = _config[configKey];
            string fullPath = string.IsNullOrWhiteSpace(dir)
                ? Path.Combine(_env.ContentRootPath, defaultRelPath)
                : (Path.IsPathRooted(dir) ? dir : Path.Combine(_env.ContentRootPath, dir));

            if (!Directory.Exists(fullPath))
            {
                Directory.CreateDirectory(fullPath);
            }

            return fullPath;
        }

        public async Task<string?> GenerarYGuardarXmlAsync(Venta venta)
        {
            try
            {
                string xmlContent = GenerarXmlUbl21(venta);
                var (xmlFirmado, _) = FirmarXmlConCertificado(xmlContent);
                string outputPath = ObtenerDirectorio("Sunat:XmlOutputPath", "App_Data/Comprobantes");

                bool esFactura = venta.TipoComprobante == "Factura";
                string serie = esFactura ? "F001" : "B001";
                string tipoDoc = esFactura ? "01" : "03";
                string correlativo = venta.Id_Venta.ToString("D8");
                string ruc = (_config["Sunat:Ruc"] ?? "20600308883").Trim();

                string fileName = $"{ruc}-{tipoDoc}-{serie}-{correlativo}.xml";
                string filePath = Path.Combine(outputPath, fileName);

                await File.WriteAllTextAsync(filePath, xmlFirmado, Utf8SinBom);
                _logger.LogInformation("XML SUNAT guardado: {FilePath}", filePath);

                return filePath;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al guardar XML SUNAT para venta {VentaId}", venta.Id_Venta);
                return null;
            }
        }

        public string GenerarXmlUbl21(Venta venta)
        {
            string rucEmisor = (_config["Sunat:Ruc"] ?? "20600308883").Trim();
            var (cpe, emisor) = ConstruirCpeYEmisor(venta, rucEmisor);
            var invoice = FacturaBoleta.GetDocumento(cpe, emisor, padNumeroConCeros: true, signature: SignatureId);
            return XmlUtil.Serializar(invoice, Utf8SinBom);
        }

        private (CPEType Cpe, EmisorType Emisor) ConstruirCpeYEmisor(Venta venta, string rucEmisor)
        {
            bool esFactura = venta.TipoComprobante == "Factura";
            string serie = esFactura ? "F001" : "B001";
            string tipoDocSunat = esFactura ? "01" : "03";
            int numeroCorrelativo = venta.Id_Venta > 0 ? venta.Id_Venta : 1;

            var emisor = new EmisorType
            {
                ruc = rucEmisor,
                razonSocial = (_config["Sunat:RazonSocial"] ?? "TOURS CHOTA EXPRESS S.A.C.").Trim(),
                nombreComercial = (_config["Sunat:NombreComercial"] ?? "CHOTA EXPRESS").Trim(),
                codigoUbigeo = (_config["Sunat:Ubigeo"] ?? "060401").Trim(),
                direccion = (_config["Sunat:Direccion"] ?? "CAL. SARA MACDOUGALL NRO. 218 BAR. SAN JOSE").Trim(),
                departamento = (_config["Sunat:Departamento"] ?? "CAJAMARCA").Trim(),
                provincia = (_config["Sunat:Provincia"] ?? "CHOTA").Trim(),
                distrito = (_config["Sunat:Distrito"] ?? "CHOTA").Trim()
            };

            decimal total = Math.Round(venta.PrecioPagado, 2);
            decimal valorVenta = Math.Round(total / 1.18m, 2);
            decimal igv = total - valorVenta;
            decimal valorUnitario = Math.Round(total / 1.18m, 10);

            var adquirente = ConstruirAdquirente(venta, esFactura, total);

            string origen = (venta.ObjetoViaje?.ObjetoRuta?.Origen ?? "ORIGEN").Trim();
            string destino = (venta.ObjetoViaje?.ObjetoRuta?.Destino ?? "DESTINO").Trim();
            string placa = (venta.ObjetoViaje?.ObjetoBus?.Placa ?? venta.ObjetoViaje?.PlacaVehiculo ?? "S/P").Trim();

            string descripcionServicio = $"SERVICIO DE TRANSPORTE DE PASAJEROS: {origen} A {destino} - ASIENTO {venta.NumeroAsiento} - BUS {placa}";

            var detalle = new ItemCPEType
            {
                codigoProducto = "78111802",
                codigoProductoSunat = "78111802",
                nombre = descripcionServicio,
                unidadMedida = "ZZ",
                cantidad = 1,
                valorVentaUnitario = valorUnitario,
                precioVentaUnitario = total,
                valorVenta = valorVenta,
                montoBaseIGV = valorVenta,
                montoIGV = igv,
                tasaIGV = 18m,
                codAfectacionIGV = "10",
                sumatoriaImpuestos = igv
            };

            var cpe = new CPEType
            {
                codigoTipoOperacion = "0101",
                codigoEstablecimiento = "0000",
                fechaEmision = venta.FechaVenta.Date,
                horaEmision = venta.FechaVenta.ToString("HH:mm:ss"),
                tipoDocumento = tipoDocSunat,
                serie = serie,
                numero = numeroCorrelativo,
                adquirente = adquirente,
                detalles = new List<ItemCPEType> { detalle },
                codMoneda = "PEN",
                totalOperacionesGravadas = valorVenta,
                sumatoriaIGV = igv,
                sumatoriaImpuestos = igv,
                valorVenta = valorVenta,
                precioVenta = total,
                importeTotal = total,
                importeTotalLetras = NumeroALetrasHelper.Convertir(total),
                informacionPago = esFactura
                    ? new InformacionPagoType { formaPago = FormaPagoType.Contado }
                    : null
            };

            return (cpe, emisor);
        }

        private static InfoPersonaType ConstruirAdquirente(Venta venta, bool esFactura, decimal total)
        {
            if (esFactura)
            {
                string rucCliente = (venta.RucEmpresa ?? "").Trim();
                string razonCliente = (venta.RazonSocialEmpresa ?? "EMPRESA CLIENTE").Trim();
                if (razonCliente.Length < 3) razonCliente = "EMPRESA CLIENTE";

                return new InfoPersonaType
                {
                    tipoDocumentoIdentificacion = "6",
                    numeroDocumentoIdentificacion = rucCliente,
                    nombre = razonCliente,
                    direccion = string.IsNullOrWhiteSpace(venta.DireccionEmpresa) ? null : venta.DireccionEmpresa.Trim()
                };
            }

            string rawTipo = (venta.ObjetoPasajero?.TipoDocumento ?? "DNI").Trim().ToUpperInvariant();
            string rawNum = (venta.ObjetoPasajero?.NumeroDocumento ?? "").Trim();
            string nombre = (venta.ObjetoPasajero?.NombreCompleto ?? "CLIENTE GENERAL").Trim();
            if (nombre.Length < 3) nombre = "CLIENTE GENERAL";

            string tipoSunat = rawTipo switch
            {
                "DNI" => "1",
                "RUC" => "6",
                "CE" => "4",
                "PASAPORTE" => "7",
                _ => "-"
            };

            if (tipoSunat == "1" && !Validaciones.IsValidDni(rawNum))
            {
                if (total < 700m)
                {
                    tipoSunat = "-";
                    rawNum = string.IsNullOrWhiteSpace(rawNum) ? "00000000" : rawNum;
                }
            }
            else if (tipoSunat == "-" && string.IsNullOrWhiteSpace(rawNum))
            {
                rawNum = "00000000";
            }

            return new InfoPersonaType
            {
                tipoDocumentoIdentificacion = tipoSunat,
                numeroDocumentoIdentificacion = rawNum,
                nombre = nombre
            };
        }

        private static List<string> ValidarCpe(CPEType cpe)
        {
            var validador = new ValidadorCPE(cpe);
            validador.OnValidarCatalogoSunat += (_, valor) => !string.IsNullOrWhiteSpace(valor);
            validador.Validar();

            return validador.Errors
                .Where(e => !e.codigo.StartsWith("V4", StringComparison.OrdinalIgnoreCase) &&
                            !e.codigo.StartsWith("S4", StringComparison.OrdinalIgnoreCase))
                .Select(e => $"{e.codigo}: {e.detalle}")
                .ToList();
        }

        private async Task<SunatEnvioResultado> EnviarANubefactAsync(Venta venta, string url, string token)
        {
            var resultado = new SunatEnvioResultado();
            try
            {
                bool esFactura = venta.TipoComprobante == "Factura";
                decimal subtotal = Math.Round(venta.PrecioPagado / 1.18m, 2);
                decimal igv = venta.PrecioPagado - subtotal;

                string clienteTipoDoc = esFactura ? "6" : (venta.ObjetoPasajero?.TipoDocumento == "DNI" ? "1" : "4");
                string clienteDoc = esFactura
                    ? (venta.RucEmpresa ?? "20000000001")
                    : (venta.ObjetoPasajero?.NumeroDocumento ?? "00000000");
                string clienteNombre = esFactura
                    ? (venta.RazonSocialEmpresa ?? "EMPRESA CLIENTE")
                    : (venta.ObjetoPasajero?.NombreCompleto ?? "CLIENTE GENERAL");
                string clienteDireccion = esFactura
                    ? (venta.DireccionEmpresa ?? "CHOTA - CAJAMARCA")
                    : "-";

                string descripcion = $"SERVICIO DE TRANSPORTE TERRESTRE DE PASAJEROS: " +
                    $"{(venta.ObjetoViaje?.ObjetoRuta?.Origen ?? "CHOTA").ToUpper()} A " +
                    $"{(venta.ObjetoViaje?.ObjetoRuta?.Destino ?? "CHICLAYO").ToUpper()} | " +
                    $"ASIENTO #{venta.NumeroAsiento} | " +
                    $"PASAJERO: {(venta.ObjetoPasajero?.NombreCompleto ?? "PASAJERO").ToUpper()}";

                var payload = new Dictionary<string, object>
                {
                    ["operacion"] = "generar_comprobante",
                    ["tipo_de_comprobante"] = esFactura ? 1 : 2,
                    ["serie"] = esFactura ? "F001" : "B001",
                    ["numero"] = venta.Id_Venta,
                    ["sunat_transaction"] = 1,
                    ["cliente_tipo_de_documento"] = clienteTipoDoc,
                    ["cliente_numero_de_documento"] = clienteDoc,
                    ["cliente_denominacion"] = clienteNombre,
                    ["cliente_direccion"] = clienteDireccion,
                    ["cliente_email"] = venta.ObjetoPasajero?.Correo ?? "",
                    ["fecha_de_emision"] = venta.FechaVenta.ToString("dd-MM-yyyy"),
                    ["moneda"] = 1,
                    ["tipo_de_cambio"] = "",
                    ["porcentaje_de_igv"] = 18.0,
                    ["total_gravada"] = subtotal,
                    ["total_inafecta"] = 0.0,
                    ["total_exonerada"] = 0.0,
                    ["total_igv"] = igv,
                    ["total"] = venta.PrecioPagado,
                    ["detraccion"] = false,
                    ["enviar_automaticamente_a_la_sunat"] = true,
                    ["enviar_automaticamente_al_cliente"] = false,
                    ["formato_de_pdf"] = "a4",
                    ["items"] = new List<object>
                    {
                        new Dictionary<string, object>
                        {
                            ["unidad_de_medida"] = "ZZ",
                            ["codigo"] = "78111802",
                            ["descripcion"] = descripcion,
                            ["cantidad"] = 1,
                            ["valor_unitario"] = subtotal,
                            ["precio_unitario"] = venta.PrecioPagado,
                            ["descuento"] = "",
                            ["subtotal"] = subtotal,
                            ["tipo_de_igv"] = 1,
                            ["igv"] = igv,
                            ["total"] = venta.PrecioPagado,
                            ["anticipo_regularizacion"] = false
                        }
                    }
                };

                var client = _httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                client.Timeout = TimeSpan.FromSeconds(15);

                string jsonString = JsonSerializer.Serialize(payload);
                var content = new StringContent(jsonString, Encoding.UTF8, "application/json");

                var response = await client.PostAsync(url, content);
                string responseBody = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(responseBody);
                    var root = doc.RootElement;

                    resultado.Exito = true;
                    resultado.Mensaje = root.TryGetProperty("sunat_description", out var desc)
                        ? desc.GetString() ?? "Comprobante aceptado por SUNAT"
                        : "Comprobante emitido con éxito";
                    resultado.PdfUrl = root.TryGetProperty("enlace_del_pdf", out var pdf) ? pdf.GetString() : null;
                    resultado.CdrUrl = root.TryGetProperty("enlace_del_cdr", out var cdr) ? cdr.GetString() : null;
                    resultado.DigestValue = root.TryGetProperty("codigo_hash", out var h) ? h.GetString() : null;
                }
                else
                {
                    resultado.Exito = false;
                    resultado.Mensaje = $"Error de respuesta ({response.StatusCode}): {responseBody}";
                }
            }
            catch (Exception ex)
            {
                resultado.Exito = false;
                resultado.Mensaje = $"Excepción al contactar OSE: {ex.Message}";
            }

            return resultado;
        }
    }
}
