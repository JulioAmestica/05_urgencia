# Contratos de integración

La API de Urgencias expone JSON mediante Minimal APIs. Rutas y respuestas propuestas para la primera versión. Los nombres del archivo y del simulador conservan su forma original.

## REST de Urgencias

| Operación | Entrada y resultado |
|---|---|
| POST /api/v1/events | Un evento. 201 aceptado, 200 repetido con resultado previo, 400 formato inválido o 422 transición rechazada con motivo. |
| GET /api/v1/queue | 200 con versión, hora del corte y lista ordenada. Una cola vacía devuelve una lista vacía. |
| GET /api/v1/queue/next | 200 con versión y primer candidato sin solicitud. 204 si no hay candidatos. Consulta sin efectos. |
| POST /api/v1/box-assignments | Comando propuesto con paciente y versión observada. 202 con identificador y estado de solicitud. 409 si cambió el candidato o la versión. |
| GET /api/v1/alerts | 200 con versión y alertas ordenadas por fecha descendente. Admite filtro opcional `since` por instante. |
| GET /api/v1/metrics | 200 con pendientes, demoras, escalamientos, reintentos, timeouts, errores y publicaciones pendientes. |

### Registro de un evento

```json
{
  "event_id": "EV-0024",
  "paciente_id": "PAC-104",
  "tipo": "triage",
  "fecha_hora": "2026-12-16T07:00",
  "categoria": 4
}
```

Todos los eventos requieren los cuatro primeros campos. El triage requiere `categoria` entera de 1 a 5. El inicio de atención requiere `box`. Se admiten los cinco tipos del [modelo de estados](dominio.md).

Ejemplo de rechazo de una segunda llegada con otro identificador.

```json
{"event_id":"EV-0111","resultado":"rechazado","motivo":"Ya existe una visita abierta para PAC-241"}
```

### Ejemplo de cola con un solo episodio ficticio

```json
{
  "version": 42,
  "corte": "2026-12-16T11:05:00-03:00",
  "pacientes": [{
    "paciente_id": "PAC-104",
    "triage": "2026-12-16T07:00:00-03:00",
    "categoria_original": 4,
    "categoria_efectiva": 3,
    "espera_minutos": 245,
    "objetivo_excedido": true,
    "escalada": true,
    "motivo": "escalada de C4 a C3: espera 245 min > 2 x 120 min",
    "estado_box": "sin_asignar"
  }]
}
```

El consumidor puede actualizar el contador visual desde el triage y el corte. El servidor decide las prioridades. Para solicitar el box del ejemplo se envía el siguiente cuerpo.

```json
{"paciente_id":"PAC-104","version":42}
```

## SignalR · /hubs/urgencias

Cada cambio de cola emite `QueueUpdated`. Los detalles se notifican mediante `PatientEscalated`, `WaitingTimeExceeded`, `SaturationDetected`, `BoxAssigned` y `BoxAssignmentFailed`. Ejemplo de mensaje para el método `QueueUpdated`.

```json
{"message_id":"a91e929b-59fc-48aa-9eb2-746c02d5cdd1","version":42,"recursos":["queue","alerts"]}
```

1. Registrar los manejadores y conectar el hub antes de leer la cola y alertas. Acumular avisos durante la carga.
2. Leer cada recurso con su versión en una misma instantánea de PostgreSQL. Mantener una versión local por recurso. Si llegó un aviso posterior durante la lectura, refrescar el recurso afectado.
3. Descartar mensajes repetidos por `message_id`. Varios mensajes pueden compartir versión. Agrupar lecturas concurrentes y descartar respuestas antiguas. Si se detecta un salto global, recargar ambas vistas.
4. Al desconectarse, indicar que los datos pueden estar desactualizados. Reintentar también el arranque fallido. Tras reconectar, repetir la sincronización completa.

La publicación al hub puede repetirse. Una notificación perdida sin otro cambio posterior puede pasar inadvertida hasta la reconexión. El outbox protege el envío desde el servidor, sin garantizar entrega individual.

## Sistema de camas · R5 y R6

Según el [contrato original](../../Requerimiento/sistema_camas_simulado.md), `POST /asignar` recibe una clave estable para la solicitud del paciente.

```json
{"paciente_id":"PAC-201","clave":"una-clave-por-paciente"}
```

Respuesta satisfactoria de ejemplo.

```json
{"paciente_id":"PAC-201","box":"BOX-3"}
```

- Latencia de 0 a 6 segundos y HTTP 503 en una de cada cinco llamadas en promedio. Se propone semilla reproducible y modo rápido con tiempos divididos por diez, incluido el timeout del conector en pruebas.
- Una clave ya asignada recupera el mismo box. Reservar atómicamente por clave y evitar asignar un box ocupado a dos solicitudes activas. Conservar el registro del simulador ante reinicios en almacenamiento propio.
- `GET /estado` lista las asignaciones realizadas. Se propone una lista JSON de objetos con `paciente_id` y `box`.
- El contrato no define liberación ni capacidad. Para el desafío se propone generar códigos disponibles sin reutilizar boxes activos. La gestión de un inventario finito requeriría acordar cómo informar la liberación.
