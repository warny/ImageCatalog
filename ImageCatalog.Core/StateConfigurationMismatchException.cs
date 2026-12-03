namespace ImageCatalog.Core;

/// <summary>Indicates that a checkpoint belongs to a different configuration.</summary>
public sealed class StateConfigurationMismatchException() :
    InvalidOperationException("Configuration différente : choisir un autre fichier d’état.");
