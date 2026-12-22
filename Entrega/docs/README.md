# Urgencias · Diseño del backend

El jefe de turno necesita saber a quién llamar, quién superó su tiempo objetivo y qué asignaciones siguen pendientes. La cola debe continuar operativa aunque el sistema de camas deje de responder durante dos horas.

**Estado** — Diseño previo a la implementación. Los datos y tiempos son ficticios. Los contratos de Urgencias son propuestas para desarrollo. El [contrato del simulador](../../Requerimiento/sistema_camas_simulado.md) y las [reglas R1–R7](../../Requerimiento/Problema_5_Back-end_E_integracion_Definicion.txt) provienen del desafío.

| Para revisar | Documento |
|---|---|
| Componentes, procesos y recuperación ante fallas | [Arquitectura](arquitectura.md) |
| Transiciones, prioridades y restricciones de PostgreSQL | [Dominio y datos](dominio.md) |
| Integración del consumidor, REST, SignalR y camas | [Contratos](contratos.md) |
| Resultados esperados, casos límite y defensa | [Verificación](verificacion.md) |

## Recorrido de un paciente

1. El sistema recibe la llegada de PAC-104 y su triage C4 a las 07:00.
2. Su objetivo vence a las 09:00. Si sigue esperando, el motor registra la demora. A las 11:00 exactas aún conserva C4.
3. Al superar 240 minutos, pasa a C3 una sola vez. A las 11:05 acumula 245 minutos. La vista muestra el motivo y mantiene la hora de triage.
4. El jefe de turno solicita un box. Si se agotan los intentos, PAC-104 conserva su posición según prioridad y espera. Solo sale de la cola con un inicio de atención válido.

## Alcance

Todo el desarrollo previsto se ubica bajo `Entrega/`. Los archivos de `Requerimiento/` son entradas de solo lectura. Quedan fuera la interfaz gráfica, la autenticación y la conexión a un sistema hospitalario real.

La documentación se preparó con asistencia de IA para analizar los archivos originales, proponer decisiones y definir pruebas. Los resultados de referencia aún deben comprobarse contra la implementación.
