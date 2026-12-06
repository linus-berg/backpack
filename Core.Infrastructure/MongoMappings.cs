using Core.Kernel;
using Core.Kernel.Models;
using MongoDB.Bson.Serialization;

namespace Core.Infrastructure;

/// <summary>
///   How models are stored in MongoDB where the driver's defaults don't fit.
///   Has to run before the driver first maps the types, so
///   <see cref="MongoDatabase" /> runs it from its static constructor.
/// </summary>
internal static class MongoMappings {
  /// <summary>
  ///   Registers the mappings, once per process.
  /// </summary>
  public static void Register() {
    if (BsonClassMap.IsClassMapRegistered(typeof(ArtifactFile))) {
      return;
    }

    BsonClassMap.RegisterClassMap<ArtifactFile>(
      map => {
        map.AutoMap();
        /* Written only when set, so a file without an override is stored
           exactly as before the field existed. Otherwise every file of every
           saved artifact would gain a null element, which adds up in
           artifacts with many versions and files. */
        map.GetMemberMap(f => f.storage_path)
           .SetShouldSerializeMethod(
             file => StoragePath.IsSet(((ArtifactFile)file).storage_path)
           );
      }
    );
  }
}
