# Dominio y modelo de datos

La unidad de atención es el episodio de urgencia. Un paciente puede regresar después del cierre de una visita. El estado de la solicitud de box se conserva por separado.

## Transiciones válidas · R1

```mermaid
stateDiagram-v2
    [*] --> Registrado: llegada
    Registrado --> EnEspera: triage C1 a C5
    EnEspera --> EnAtencion: inicio_atencion con box
    EnAtencion --> Alta: alta
    EnAtencion --> Hospitalizado: hospitalizacion
    Alta --> [*]
    Hospitalizado --> [*]
```

```mermaid
stateDiagram-v2
    [*] --> SinAsignar
    SinAsignar --> Solicitando: reservar solicitud
    Solicitando --> Asignado: respuesta válida
    Solicitando --> Pendiente: intentos agotados
    Pendiente --> Solicitando: recuperar con la misma clave
    SinAsignar --> Pendiente: circuito abierto
    SinAsignar --> Asignado: inicio histórico con box
```

- Registrar cada `event_id` válido una sola vez, incluso si se rechaza la transición. Una repetición devuelve el resultado previo sin repetir efectos. Una corrección requiere otro identificador.
- Validar campos y estado previo. Un alta sin triage se informa y conserva sin crear un episodio artificial. Una segunda llegada con otro identificador durante la misma visita se rechaza.
- En vivo, verificar el box de inicio contra la asignación confirmada. Si llega un inicio externo mientras hay una solicitud pendiente, detener los reintentos, conciliar por clave y registrar cualquier discrepancia. Nunca reemplazar silenciosamente un box confirmado.
- Para reproducir el archivo, ordenar por fecha y hora de ocurrencia. En empates procesar llegada, triage, inicio de atención y cierre, en ese orden. Desempatar dentro de cada fase por `event_id` ordinal. Aceptar el box informado sin invocar el simulador. En vivo se evalúa contra el estado confirmado al recibir el evento.

## Cola, demoras y alertas · R2–R4 y R7

El tiempo se mide desde el triage hasta el inicio de atención. Se conserva el objetivo de la categoría original para explicar la demora y evitar escalamientos encadenados. Fuente de los objetivos en [minutos](../../Requerimiento/tiempos_objetivo.json).

| Categoría inicial | Objetivo | Único escalamiento permitido |
|---|---:|---|
| C1 | 0 | Ninguno. Prioridad inmediata. |
| C2 | 10 | Ninguno |
| C3 | 60 | A C2 después de 120 minutos |
| C4 | 120 | A C3 después de 240 minutos |
| C5 | 240 | A C4 después de 480 minutos |

1. Incluir todos los episodios en espera, también los pendientes de box. Para una solicitud nueva seleccionar únicamente los que todavía no tienen solicitud.
2. Registrar una alerta de demora por episodio al superar el objetivo. Comparar la duración exacta antes de redondearla para mostrarla. Para límites estrictos, programar el primer instante representable posterior al umbral.
3. Persistir el escalamiento solo si la espera supera el doble del objetivo. Guardar la evidencia al cambiar y calcular la explicación de la vista con la espera al corte.
4. Ordenar por categoría efectiva ascendente, triage más antiguo y, como desempate propuesto, código externo del paciente.
5. Contar C3 efectivos después de los cambios. Si hay al menos cinco y pasaron 60 minutos desde la última alerta de saturación, emitir una. Reevaluar al cambiar la cola y al terminar la ventana si persiste la saturación. Serializar la decisión sobre la última emisión para impedir duplicados.

## Relaciones de PostgreSQL

```mermaid
erDiagram
    PATIENT ||--o{ EMERGENCY_VISIT : tiene
    EMERGENCY_VISIT o|--o{ PATIENT_EVENT : recibe
    EMERGENCY_VISIT ||--o| PRIORITY_ESCALATION : registra
    EMERGENCY_VISIT ||--o| BOX_ASSIGNMENT : solicita
    BOX_ASSIGNMENT ||--o{ ASSIGNMENT_ATTEMPT : acumula
    EMERGENCY_VISIT o|--o{ ALERT : origina
    VIEW_REVISION ||--o{ OUTBOX_MESSAGE : agrupa
```

Propuesta de almacenamiento con UUID internos, códigos externos de texto e instantes `timestamptz`. Para las entradas ficticias sin desfase se propone interpretar la hora local de `America/Santiago`. Los cortes de prueba conservan esa referencia.

| Tabla | Datos e invariantes |
|---|---|
| patient | Identificador externo único. |
| emergency_visit | Paciente, estado, llegada, triage, inicio, cierre, categorías original y efectiva entre 1 y 5 tras triage. Índice único parcial por paciente con visita abierta. |
| patient_event | event_id único, paciente externo, visita opcional, tipo, ocurrencia, recepción, contenido JSONB, resultado, motivo y estados previo y posterior. |
| priority_escalation | Visita única, categoría anterior y nueva, instante, espera y motivo. |
| box_assignment | Visita única, clave única, estado, box opcional, fecha de solicitud, confirmación y próximo intento. |
| assignment_attempt | Asignación, ciclo, número de intento, instante, duración y resultado. Combinación de asignación, ciclo e intento única. |
| alert | Tipo, instante, mensaje, visita opcional y cantidad C3 para saturación global. |
| view_revision | Versión global creciente por cambio visible. Asignar en orden de confirmación mediante un contador transaccional compartido. |
| outbox_message | Identificador único, versión, tipo, contenido JSONB, intentos, próximo envío y fecha de publicación opcional. |

La cola se deriva de los episodios. La selección del siguiente y la reserva de su solicitud se realizan en una transacción corta. Si compiten dos operadores por la misma versión, solo uno puede reservarla. Las consultas de lectura no asignan boxes.
