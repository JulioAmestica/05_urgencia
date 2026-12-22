# Urgencias · ¿Quién sigue y quién lleva demasiado tiempo esperando?

[![Pruebas y Docker](https://github.com/JulioAmestica/05_urgencia/actions/workflows/urgencias.yml/badge.svg?branch=main)](https://github.com/JulioAmestica/05_urgencia/actions/workflows/urgencias.yml)

Backend en **.NET 10** para un servicio de urgencias ficticio. A partir de los eventos de triage, ordena la cola, explica los cambios de prioridad y solicita boxes. Si el sistema de camas deja de responder, el equipo de turno puede seguir registrando pacientes y consultando las demoras.

[Demostración](#demostración) · [Arquitectura](#arquitectura) · [Caída de camas](#qué-pasa-si-camas-falla-durante-dos-horas) · [Pruebas](#pruebas) · [Guía técnica](Entrega/README.md)

> Ejercicio de integración para el Build Day. Los [datos](Requerimiento/LEEME.txt) son ficticios y las reglas de prioridad provienen del [enunciado](Requerimiento/Problema_5_Back-end_E_integracion_Definicion.txt).

## Un turno a las 11:05

PAC-104 llegó al triage a las 07:00 como C4. Su objetivo era de 120 minutos. A las 11:00 llevaba exactamente el doble y seguía en C4. Cinco minutos después ya había superado el umbral. El sistema lo ubica en C3 y conserva el motivo del cambio.

| Turno | Paciente | Triage | Espera | Prioridad efectiva |
| ---: | --- | ---: | ---: | --- |
| 1 | PAC-103 | 10:20 | 45 min | C2 |
| 2 | **PAC-104** | **07:00** | **245 min** | **C4 → C3** |
| 3 | PAC-101 | 10:00 | 65 min | C3 |
| 4 | PAC-102 | 10:05 | 60 min | C4 |

PAC-104 queda delante de PAC-101 porque, a igual categoría efectiva, tiene el triage más antiguo. La API devuelve la explicación exacta del [caso de aceptación](Requerimiento/ejemplos_aceptacion.json).

```json
{
  "paciente_id": "PAC-104",
  "categoria_efectiva": 3,
  "escalada": true,
  "motivo": "escalada de C4 a C3: espera 245 min > 2 x 120 min"
}
```

## Demostración

Con Docker Compose y PowerShell, ejecutar desde la raíz del repositorio. Para reproducir el turno histórico basta con la API y el simulador.

```powershell
docker compose -f Entrega/docker-compose.yml up -d --build
Invoke-RestMethod http://localhost:5080/health
```

Cuando la API responda `Healthy`, cargar las 311 líneas originales y obtener la cola de mediodía. La reproducción respeta las fechas locales del archivo y no reserva boxes.

```powershell
$eventos = Get-Content Requerimiento/eventos.jsonl -Encoding UTF8
$body = '{"corte":"2026-12-16T12:00","eventos":[' + ($eventos -join ',') + ']}'
$turno = Invoke-RestMethod -Method Post -Uri http://localhost:5080/api/v1/replay -ContentType application/json -Body $body
$turno | Select-Object eventos_hasta_el_corte, duplicados_ignorados, rechazados
$turno.cola.Count
$turno.cola | Select-Object -First 5 paciente_id, categoria_efectiva, espera_minutos, motivo
```

| Resultado esperado a las 12:00 | Valor |
| --- | ---: |
| Eventos hasta el corte | 161 |
| Duplicados ignorados | 5 |
| Transiciones rechazadas | 4 |
| Pacientes en espera | 25 |

Para detener la demostración, ejecutar `docker compose -f Entrega/docker-compose.yml down`. Para operar en vivo, seguir la [configuración de PostgreSQL y la clave de API](Entrega/README.md#postgresql).

## Arquitectura

```mermaid
flowchart LR
    T[Triage] -->|Eventos| API[API de urgencias]
    J[Jefe de turno] -->|Cola, alertas y solicitudes| API
    API -->|Eventos y decisiones| DB[(PostgreSQL)]
    DB -->|Historial| Q[Cola y reloj]
    Q -->|Prioridades y demoras| API
    DB -->|Solicitudes pendientes| W[Proceso de reservas]
    W <-->|HTTP con clave estable| C[Simulador de camas]
    W -->|Resultado e intentos| DB
    DB -->|Outbox| S[Publicador SignalR]
    S -->|Avisos| J
```

**La visita y la reserva tienen estados independientes.** Una visita pasa por llegada, triage, inicio de atención y cierre por alta u hospitalización. Reservar un box no termina la espera. Solo el evento `inicio_atencion` retira al paciente de la cola.

- **Eventos.** El identificador `event_id` permite repetir una solicitud y recuperar la decisión original. Las transiciones rechazadas también quedan registradas.
- **Reloj.** La cola se actualiza aunque no entren eventos. C3, C4 y C5 pueden subir una categoría una sola vez. Con cinco o más C3 efectivos se emite como máximo una alerta de saturación por hora.
- **Reservas.** La API comprueba el candidato y la versión observada antes de aceptar una solicitud. Si otra operación cambió la cola, responde `409` y el cliente debe volver a consultar.
- **Avisos.** El publicador recupera mensajes pendientes desde PostgreSQL. El cliente deduplica por `message_id` y vuelve a consultar la API al reconectar.

### API en vivo

Las rutas de esta tabla requieren la cabecera `X-API-Key`. Los servicios exponen `GET /health` en los puertos `5080` (API) y `5081` (simulador).

| Operación | Ruta | Resultado |
| --- | --- | --- |
| Registrar un evento | `POST /api/v1/events` | Decisión y versión |
| Consultar la cola | `GET /api/v1/queue` | Prioridad, espera, motivo y estado del box |
| Elegir el próximo candidato | `GET /api/v1/queue/next` | Paciente y versión, o `204` |
| Solicitar un box | `POST /api/v1/box-assignments` | `202` confirma que la solicitud quedó guardada |
| Consultar alertas | `GET /api/v1/alerts` | Historial con filtro opcional `since` |
| Revisar la operación | `GET /api/v1/metrics` | Pendientes, demoras, reintentos, errores y publicaciones |
| Recibir avisos | `/hubs/urgencias` | Conexión SignalR |

## ¿Qué pasa si camas falla durante dos horas?

1. **La cola sigue operativa.** La API guarda la solicitud y libera la transacción antes de llamar a camas. Cada ciclo permite hasta tres intentos de tres segundos cada uno.
2. **La falla queda visible.** Si se agotan los intentos, el paciente continúa en la cola con estado `pendiente`. Se registra una alerta y el circuito suspende las llamadas durante 30 segundos.
3. **La prioridad se recalcula.** El reloj sigue evaluando demoras y escalamientos. Al vencer la pausa, el proceso toma la solicitud elegible con mayor prioridad.
4. **La recuperación conserva la identidad.** Los reintentos usan la misma clave incluso después de reiniciar la API. Si la atención ya comenzó, una respuesta tardía incompatible queda registrada para conciliación.

La [demostración de caída prolongada](Entrega/docs/verificacion.md#demostración-de-caída-prolongada) adelanta un reloj controlado dos horas y comprueba el ingreso de un C1 durante la interrupción. La prueba de carga mide por separado la consistencia de las reservas concurrentes.

## Pruebas

Con el SDK de .NET 10, desde la raíz del repositorio, ejecutar los criterios de aceptación sin servicios externos.

```powershell
dotnet test Entrega/tests/Urgencias.AcceptanceTests -c Release
```

Para ejecutar la suite completa, definir `URGENCIAS_TEST_DB` con una conexión a un PostgreSQL descartable con permiso para crear bases y ejecutar `dotnet test Entrega/Urgencias.slnx -c Release`. Sin esa variable se omiten las pruebas que requieren PostgreSQL.

| Evidencia de la entrega | Resultado |
| --- | --- |
| [Pruebas unitarias](Entrega/tests/Urgencias.UnitTests) | 12 aprobadas |
| [Criterios de aceptación y reproducción histórica](Entrega/tests/Urgencias.AcceptanceTests) | 9 aprobadas |
| [Integración](Entrega/tests/Urgencias.IntegrationTests) | 21 aprobadas |
| Reservas concurrentes | 256 solicitudes, 32 visitas, 32 boxes distintos tras reiniciar |
| [GitHub Actions en main](https://github.com/JulioAmestica/05_urgencia/actions/runs/51198730327) | Pruebas y Docker aprobados |

El [flujo de integración continua](.github/workflows/urgencias.yml) guarda resultados TRX, construye las imágenes sin caché y verifica que una reserva sobreviva a la recreación del simulador.

## Alcance y decisiones

La implementación admite una instancia de la API y un simulador por archivo de reservas. Reconstruir la cola desde el historial facilita la recuperación y limita el volumen que puede procesar esta versión. La prueba concurrente valida la consistencia de las asignaciones, sin establecer una capacidad de producción.

Se utilizó Codex para analizar los datos ficticios, implementar servicios y pruebas, revisar cambios y preparar la documentación. La [guía técnica](Entrega/README.md#uso-de-ia) describe un fallo de concurrencia detectado durante la revisión y cómo se comprobó la corrección.

[Modelo de dominio](Entrega/docs/dominio.md) · [Diseño de arquitectura](Entrega/docs/arquitectura.md) · [Contratos](Entrega/docs/contratos.md) · [Guía de verificación](Entrega/docs/verificacion.md)
