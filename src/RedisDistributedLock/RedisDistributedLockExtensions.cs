using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RedisDistributedLock.Abstractions;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Linq;

namespace RedisDistributedLock;

// Public API: consumers call each overload and chain calls on the returned service collection
// ReSharper disable MemberCanBePrivate.Global, UnusedMethodReturnValue.Global, UnusedMember.Global
/// <summary>Registers <see cref="IDistributedLockManager" /> in a service collection.</summary>
public static class RedisDistributedLockExtensions
{
    private const string BindingRequiresUnreferencedCode =
        "Binds the options from configuration by reflection, which trimming can break.";

    private const string BindingRequiresDynamicCode =
        "Binds the options from configuration by reflection, which native AOT can break.";

    /// <summary>
    ///     Registers a lock manager configured only through its options, e.g. to reuse existing connections via
    ///     <see cref="RedisDistributedLockOptions.ConnectionMultiplexers" />.
    /// </summary>
    public static IServiceCollection AddRedisDistributedLock(
        this IServiceCollection services,
        Action<RedisDistributedLockOptions> configureRedisDistributedLockOptions
    )
    {
        services.Configure(configureRedisDistributedLockOptions);
        return services.AddLockManager(null);
    }

    /// <summary>
    ///     Registers a lock manager configured through its options and other services, e.g. to reuse an
    ///     <c>IConnectionMultiplexer</c> registered in the same container.
    /// </summary>
    public static IServiceCollection AddRedisDistributedLock(
        this IServiceCollection services,
        Action<RedisDistributedLockOptions, IServiceProvider> configureRedisDistributedLockOptions
    )
    {
        services.AddOptions<RedisDistributedLockOptions>().Configure(configureRedisDistributedLockOptions);
        return services.AddLockManager(null);
    }

    /// <summary>
    ///     Registers a lock manager whose options are bound from configuration, e.g.
    ///     <c>configuration.GetSection("RedisDistributedLock")</c>.
    /// </summary>
    [RequiresUnreferencedCode(BindingRequiresUnreferencedCode)]
    [RequiresDynamicCode(BindingRequiresDynamicCode)]
    public static IServiceCollection AddRedisDistributedLock(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services.AddOptions<RedisDistributedLockOptions>().Bind(configuration);
        return services.AddLockManager(null);
    }

    /// <summary>
    ///     Registers a lock manager as a keyed service, resolved with <c>[FromKeyedServices(name)]</c> or
    ///     <c>GetRequiredKeyedService&lt;IDistributedLockManager&gt;(name)</c>, and configured through the options of the same
    ///     name. For locks on more than one set of Redis masters, or with different options.
    /// </summary>
    public static IServiceCollection AddKeyedRedisDistributedLock(
        this IServiceCollection services,
        string name,
        Action<RedisDistributedLockOptions> configureRedisDistributedLockOptions
    )
    {
        services.Configure(name, configureRedisDistributedLockOptions);
        return services.AddLockManager(name);
    }

    /// <summary>
    ///     Registers a lock manager as a keyed service, configured through the options of the same name and other
    ///     services.
    /// </summary>
    public static IServiceCollection AddKeyedRedisDistributedLock(
        this IServiceCollection services,
        string name,
        Action<RedisDistributedLockOptions, IServiceProvider> configureRedisDistributedLockOptions
    )
    {
        services.AddOptions<RedisDistributedLockOptions>(name).Configure(configureRedisDistributedLockOptions);
        return services.AddLockManager(name);
    }

    /// <summary>Registers a lock manager as a keyed service, whose options are bound from configuration.</summary>
    [RequiresUnreferencedCode(BindingRequiresUnreferencedCode)]
    [RequiresDynamicCode(BindingRequiresDynamicCode)]
    public static IServiceCollection AddKeyedRedisDistributedLock(
        this IServiceCollection services,
        string name,
        IConfiguration configuration
    )
    {
        services.AddOptions<RedisDistributedLockOptions>(name).Bind(configuration);
        return services.AddLockManager(name);
    }

    /// <param name="services">The service collection.</param>
    /// <param name="name">The key and the options name, or null for the unkeyed lock manager.</param>
    private static IServiceCollection AddLockManager(this IServiceCollection services, string? name)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(
            ServiceDescriptor
                .Singleton<IValidateOptions<RedisDistributedLockOptions>, RedisDistributedLockOptionsValidator>()
        );
        if (name == null)
        {
            services.TryAddSingleton<IDistributedLockManager>(serviceProvider =>
                CreateLockManager(serviceProvider, null)
            );
        }
        else
        {
            services.TryAddKeyedSingleton<IDistributedLockManager>(
                name,
                (serviceProvider, _) => CreateLockManager(serviceProvider, name)
            );
        }

        return services;
    }

    private static RedisDistributedLockManager CreateLockManager(IServiceProvider serviceProvider, string? name) => new(
        serviceProvider.GetRequiredService<IOptionsMonitor<RedisDistributedLockOptions>>()
            .Get(name ?? Options.DefaultName),
        serviceProvider.GetService<ILogger<RedisDistributedLockManager>>(),
        serviceProvider.GetService<IMeterFactory>(),
        name
    );

    /// <summary>Registers a lock manager that uses a single Redis instance.</summary>
    // Shipped in 3.0 with an optional parameter next to the other overload's; can't change without breaking callers
#pragma warning disable RS0026
    public static IServiceCollection AddRedisDistributedLock(
        this IServiceCollection services,
        string redisConnectionString,
        Action<RedisDistributedLockOptions>? customiseRedisDistributedLockOptions = null
    ) => services.AddRedisDistributedLock(options =>
        {
            options.RedisConnectionString = redisConnectionString;
            customiseRedisDistributedLockOptions?.Invoke(options);
        }
    );

    /// <summary>Registers a lock manager that uses the Redlock algorithm across multiple independent Redis masters.</summary>
    public static IServiceCollection AddRedisDistributedLock(
        this IServiceCollection services,
        IEnumerable<string> redisConnectionStrings,
        Action<RedisDistributedLockOptions>? customiseRedisDistributedLockOptions = null
    ) => services.AddRedisDistributedLock(options =>
        {
            options.RedisConnectionStrings = redisConnectionStrings.ToList();
            customiseRedisDistributedLockOptions?.Invoke(options);
        }
    );
#pragma warning restore RS0026
}
