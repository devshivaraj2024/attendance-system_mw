// The Worker SDK's implicit usings cover Hosting/Logging/DI but not Options,
// which every service here binds against.
global using Microsoft.Extensions.Options;
