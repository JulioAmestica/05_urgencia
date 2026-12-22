# Arquitectura y continuidad de servicio

Un monolito modular en C# y .NET 10 concentra las reglas de urgencias. Docker Compose ejecutará tres contenedores locales. Separar el simulador permite interrumpirlo y medir el comportamiento de la API durante una caída.

```mermaid
flowchart LR
    T[Triage] -->|POST events| A
    J[Jefe de turno] -->|REST| A
    subgraph API[Contenedor Urgencias.Api]
        A[Minimal APIs] --> U[Casos de uso]
        W[Procesos en segundo plano] --> U
        U --> D[Dominio]
        U --> P[Puertos]
        P --> E[EF Core]
        P --> C[HTTP y Polly]
        P --> H[SignalR]
    end
    E --> DB[(PostgreSQL)]
    C --> S[Urgencias.CamasSimulator]
    H -->|Notificaciones| J
```

## Dependencias en Entrega/src

| Proyecto | Responsabilidad |
|---|---|
| Urgencias.Domain | Episodios, estados, prioridades y reglas puras. Recibe el instante de evaluación como dato. |
| Urgencias.Application | Casos de uso, límites transaccionales y puertos de persistencia, notificación y asignación. Depende de Domain. |
| Urgencias.Infrastructure | Implementa los puertos con EF Core, PostgreSQL y HTTP con Polly. |
| Urgencias.Api | Compone dependencias, registra procesos, expone Minimal APIs y aloja el hub SignalR. |
| Urgencias.CamasSimulator | API independiente con latencia, fallas y registro de asignaciones por clave. |

El diseño inicial contempla una instancia de la API. La cola en memoria se puede reconstruir. Antes de añadir réplicas habrá que coordinar la ejecución de procesos y la difusión a clientes conectados a distintas instancias.

## Cuándo se ejecuta cada proceso

| Proceso | Activación y trabajo |
|---|---|
| DeadlineSchedulerWorker | Espera hasta el próximo vencimiento de espera, escalamiento o reevaluación de saturación. |
| BoxRecoveryWorker | Cada 30 segundos, como intervalo inicial configurable, recupera solicitudes pendientes elegibles. |
| ReconciliationWorker | Cada 60 segundos contrasta los vencimientos con la base y repara omisiones. |
| OutboxPublisherWorker | Se despierta tras confirmar cambios, al arrancar y periódicamente para recuperar publicaciones pendientes. |

Los eventos entrantes se procesan al recibirlos. El planificador usa `TimeProvider` y una `PriorityQueue` ordenada por instante. Un nuevo vencimiento anterior interrumpe la espera. Al despertar, el motor vuelve a comprobar el episodio y su versión para descartar entradas obsoletas. Al reiniciar, procesa pendientes vencidos y reconstruye los próximos plazos desde PostgreSQL.

## Confirmación y publicación

```mermaid
sequenceDiagram
    participant M as Motor
    participant DB as PostgreSQL
    participant P as Publicador
    participant H as SignalR
    participant C as Consumidor
    M->>DB: Confirmar estado, versión y outbox juntos
    DB-->>M: Transacción confirmada
    M->>P: Avisar que hay trabajo
    P->>DB: Leer mensajes pendientes
    P->>H: Publicar con identificador y versión
    H-->>C: Notificar cambio
    P->>DB: Marcar publicación exitosa
```

Cada transacción que modifica la vista incrementa una versión global y guarda sus mensajes en la misma transacción. El publicador reintenta con espera creciente tras una falla. Si cae después del envío y antes de marcarlo, puede repetir el mensaje. La marca acredita el envío al hub, sin confirmar recepción individual. El [consumidor](contratos.md) se resincroniza por REST.

## Si camas cae durante dos horas

1. Confirmar la solicitud y su clave estable antes de llamar por HTTP. Liberar la transacción durante la espera.
2. Aplicar un máximo de tres intentos por ciclo, de hasta tres segundos cada uno. Registrar el resultado de cada intento. Un timeout deja incierto el resultado remoto.
3. Al agotar el ciclo, marcar pendiente y emitir una alerta por episodio de falla. Mientras el circuito esté abierto, dejar las nuevas solicitudes pendientes sin llamadas inútiles.
4. Mantener triage, cola, vencimientos y alertas activos. El proceso de recuperación prueba la disponibilidad de forma limitada. Al restablecerse, procesa pendientes por prioridad vigente en lotes acotados.
5. Antes de reintentar, verificar que el episodio siga esperando. Reutilizar la clave original incluso tras reinicios. Una respuesta tardía incompatible con el estado actual requiere conciliación y registro, sin reabrir la visita.

La recuperación automática es una política propuesta adicional a R5–R6. Cada ciclo queda registrado por separado. Medir pendientes, antigüedad del más antiguo, intentos, latencias, errores 503, timeouts y retraso del outbox.
