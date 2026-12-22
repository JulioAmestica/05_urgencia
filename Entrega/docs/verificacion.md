# Plan de verificación y defensa

Estos son resultados esperados. Aún no se han ejecutado pruebas del backend. Usar los [eventos ficticios](../../Requerimiento/eventos.jsonl), el [diccionario](../../Requerimiento/LEEME.txt) y los [resultados de referencia](../../Requerimiento/ejemplos_aceptacion.json) sin modificarlos.

## Criterios de aceptación

| Caso | Preparación | Evidencia esperada |
|---|---|---|
| CA1 · R3 | Solo PAC-101 a PAC-104 hasta las 11:05 del 16-12-2026 | Orden PAC-103, PAC-104, PAC-101, PAC-102. |
| CA2 · R2 y R4 | PAC-104 en C4 desde las 07:00 | A las 11:00 sigue C4. A las 11:05 aparece C3 con un registro y motivo `escalada de C4 a C3: espera 245 min > 2 x 120 min`. |
| CA3 · R1 | Repetir un evento con el mismo identificador | Estado, escalamientos, alertas y notificaciones iguales a una sola ejecución. |
| CA4 · R1 | Enviar alta antes del triage | Rechazo informado y registrado. La visita no avanza. |
| CA5 · R5 | Simular dos fallas y un éxito | Tres intentos con la misma clave. Una sola asignación en GET /estado. |
| CA6 · R6 | Agotar tres intentos sin respuesta | Paciente pendiente de box, visible en cola, con alerta y trazabilidad de intentos. |

## Reproducción del día

1. Procesar las 311 líneas con reloj controlado. En el corte de las 12:00 incluir eventos hasta esa hora. La referencia espera 161 entradas, 5 duplicados ignorados, 4 rechazos y 25 pacientes en espera. Comparar también el orden, las categorías efectivas y las marcas de escalamiento de toda la lista.
2. Verificar los rechazos EV-9001 (alta sin llegada), EV-9003 (inicio sin triage), EV-9004 (triage sin llegada) y EV-0111 (segunda llegada de PAC-241 tras EV-9002). Los tres eventos deliberadamente desordenados explican solo parte de los rechazos.
3. Para R7, recorrer el archivo completo, incluidos los registros posteriores a las 18:00. Comparar las 11 emisiones de referencia a las 07:14, 08:18, 10:06, 11:08, 12:08, 13:09, 14:10, 15:13, 16:13, 17:13 y 18:14.

**Punto pendiente de validación.** La referencia da horas de alerta, sin especificar si el motor se evalúa solamente al llegar eventos. El planificador continuo puede emitir antes al vencer la ventana de 60 minutos. Contrastar ambos instantes con el reloj de prueba y documentar cualquier diferencia antes de dar R7 por validada.

Los eventos históricos EV-0008 y EV-0015 informan BOX-2 para PAC-203 y PAC-205 sin cierre registrado entre ambos. No deducir ocupación histórica ni solicitar nuevos boxes durante la reproducción.

## Pruebas complementarias previstas en Entrega/tests

| Proyecto | Comprobación |
|---|---|
| Urgencias.UnitTests | Reloj controlado, límites estrictos, C1 inmediato, escalamiento único, C3 efectivo y saturación con 4 y 5 personas. |
| Urgencias.IntegrationTests | PostgreSQL real aislado, dos solicitudes simultáneas, respuesta perdida después de asignar, reinicio con outbox pendiente y reconexión durante una lectura. |
| Urgencias.AcceptanceTests | CA1–CA6, corte del mediodía y alertas del día completo mediante las interfaces públicas. |

## Demostración de caída prolongada

Deshabilitar el simulador en un entorno aislado y avanzar dos horas con reloj controlado. Registrar un nuevo C1 mientras existen solicitudes pendientes. Comprobar que la cola y las alertas siguen actualizándose y que el circuito limita los intentos. Reiniciar la API, recuperar el simulador y contrastar las claves y asignaciones con GET /estado. Verificar que los pendientes se recuperan por prioridad sin duplicar boxes ni iniciar atenciones automáticamente.
