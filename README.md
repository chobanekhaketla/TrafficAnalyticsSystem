# 🚦 Traffic Analytics System

An event-driven traffic intelligence platform combining computer vision, distributed systems and data analytics, designed to establish a foundation for Intelligent Transportation Systems (ITS) in Lesotho. 🇱🇸

## Motivation

The inspiration for this project came from observing a group of apparent university students sitting alongside a road wearing reflective vests, equipped with pencils, notebooks and paper. They appeared to be conducting a manual traffic survey, possibly for a road construction project.

I began wondering whether I could develop an accessible tool that would allow researchers to gradually transition away from manual vehicle counting.

As I explored the idea further, my interest shifted towards the information that could be derived from vehicle counts and the problems that information could help solve.

Despite being a relatively small country, Lesotho experiences considerable traffic congestion. I believe the growing availability of affordable Japanese vehicle imports has contributed to increasing pressure on existing road infrastructure. I have also observed traffic police employing unconventional methods to alleviate congestion, including temporarily redirecting vehicles into opposing lanes.

These observations inspired me to build something beyond a vehicle-counting application — a platform capable of collecting traffic data, identifying patterns and eventually supporting informed transportation decisions.

## Project Overview

The Traffic Analytics System is a modular, event-driven platform that collects, processes, stores and visualises vehicle detection telemetry from independent data producers.

The current implementation consists of a fully functional Flutter mobile application, a distributed .NET backend, a traffic simulator and a web-based analytics dashboard.

The mobile application performs computer vision inference directly on the device, transmitting structured vehicle detection events rather than raw images to the backend.

## Architecture & Design Philosophy

Accessibility, modularity and extensibility are central to the system's design.

Given the financial constraints of developing dedicated monitoring hardware, a smartphone application was the most practical starting point. However, the underlying architecture was deliberately designed to remain independent of the data collection device.

Through shared telemetry contracts and loosely coupled services, smartphones, roadside cameras, edge computing devices and other compatible sensors can operate as interchangeable data producers without requiring fundamental changes to the backend.

This allows the platform to evolve incrementally alongside available resources and infrastructure.

## System Components

| Component | Responsibility |
|---|---|
| Flutter Mobile Application | On-device vehicle detection, classification and telemetry submission. |
| `Traffic.Core` | Shared contracts, event definitions, validation and serialisation. |
| `Traffic.Ingestion.Proxy` | Authenticated telemetry ingestion and reliable event publishing. |
| `Traffic.Analytics.Engine` | Asynchronous event processing, deduplication and persistence. |
| `Traffic.SchemaRegistry` | Runtime schema and version validation. |
| `Traffic.Simulator` | Synthetic traffic generation for development and testing. |
| `Traffic.Dashboard` | Web-based traffic statistics and data visualisation. |
| `Traffic.Database.Migrations` | Database schema management and migrations. |

## Technology Stack

| Category | Technologies |
|---|---|
| Backend | C#, .NET 9, ASP.NET Core |
| Mobile | Flutter, Dart |
| Computer Vision | YOLOv8n, TensorFlow Lite |
| Messaging | RabbitMQ, Protocol Buffers |
| Database | PostgreSQL |
| Infrastructure | Docker, Docker Compose |
| Observability | OpenTelemetry |
| Testing & CI | xUnit, Testcontainers, GitHub Actions |

## Engineering Features

The platform incorporates established distributed systems patterns to improve reliability, maintainability and extensibility:

- **Contract-first architecture** — language-independent communication between data producers and backend services.
- **Event-driven processing** — asynchronous communication through RabbitMQ.
- **Transactional outbox** — reliable event publishing during temporary service interruptions.
- **Idempotency** — prevention of duplicate event processing.
- **Failure handling** — retry mechanisms and dead-letter queues.
- **Schema management** — versioned telemetry contracts.
- **Security** — API authentication, rate limiting and protected dashboard access.
- **Observability** — structured logging and distributed tracing.

## Current Status

The mobile application and .NET backend are fully integrated and functional end to end.

The system currently supports vehicle detection and classification, structured telemetry ingestion, persistent data storage, synthetic traffic generation and dashboard-based visualisation of vehicle observations.

The backend has 129 documented automated tests covering individual components and integration workflows.

The mobile application is a completed companion implementation maintained separately from this repository.

## Getting Started

Clone the repository:

```bash
git clone https://github.com/chobanekhaketla/TrafficAnalyticsSystem.git
cd TrafficAnalyticsSystem
```

Configure the required environment variables using the provided `.env.example` template.

Start the platform with synthetic traffic generation enabled:

```bash
docker compose --profile simulator up --build
```

| Service | Address |
|---|---|
| Analytics Dashboard | `http://localhost:8080` |
| Ingestion API | `http://localhost:5000` |

## Future Development

- Development and deployment of proprietary roadside monitoring infrastructure.
- Exploration of Google edge AI and computer vision technologies.
- Continuous vehicle detection, tracking and directional flow analysis.
- Geospatial traffic monitoring and visualisation.
- Historical traffic pattern analysis and congestion forecasting.
- Commercial traffic datasets, analytical reports and data access APIs.
- Integration with intelligent transportation and smart-city infrastructure.

## Long-Term Vision

My ambition is to establish an independent traffic data collection and intelligence network in Lesotho.

The next stage involves obtaining the necessary permissions to install roadside poles equipped with dedicated cameras and edge computing devices, enabling continuous traffic monitoring across strategically selected locations.

Beyond the software itself, I envision a sustainable business centred around collecting, processing and commercialising reliable traffic data.

This information could support municipalities, transportation authorities, civil engineering firms, researchers and urban planners in making informed decisions regarding congestion management, road development and transportation infrastructure.

Ultimately, the project represents an incremental approach towards Intelligent Transportation Systems and smarter urban infrastructure in Lesotho.

---

**Developed by Chobane Khaketla 🇱🇸**
