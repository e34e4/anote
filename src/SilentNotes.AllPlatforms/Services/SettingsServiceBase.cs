// Copyright © 2018 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Security;
using System.Text;
using System.Xml.Linq;
using SilentNotes.Models;
using SilentNotes.Workers;
using VanillaCloudStorageClient;

namespace SilentNotes.Services
{
    /// <summary>
    /// Overrideable base implementation of the <see cref="ISettingsService"/> interface.
    /// </summary>
    public abstract class SettingsServiceBase : ISettingsService
    {
        private static readonly object FileLock = new object();

        /// <summary>Gets the injected dependency to an xml file service.</summary>
        protected readonly IXmlFileService _xmlFileService;

        /// <summary>Gets the injected dependency to a data protection service</summary>
        protected readonly IDataProtectionService _dataProtectionService;

        private readonly System.Collections.Generic.HashSet<string> _undecryptableCiphertexts =
            new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

        private SettingsModel _cachedSettings;

        /// <summary>
        /// Initializes a new instance of the <see cref="SettingsServiceBase"/> class.
        /// </summary>
        public SettingsServiceBase(IXmlFileService xmlFileService, IDataProtectionService dataProtectionService)
        {
            _xmlFileService = xmlFileService;
            _dataProtectionService = dataProtectionService;
        }

        /// <inheritdoc/>
        public SettingsModel LoadSettingsOrDefault()
        {
            if (_cachedSettings != null)
                return _cachedSettings; // Take it from cache if available

            lock (FileLock)
            {
                if (_cachedSettings != null)
                    return _cachedSettings;

                SettingsModel result = null;
                bool modelWasUpdated = false;
                bool loadFailedWithExistingFile = false;
                string xmlFilePath = Path.Combine(GetDirectoryPath(), SettingsModel.UserSettingsFileName);
                bool fileExists = File.Exists(xmlFilePath) || File.Exists(xmlFilePath + ".ready");

                try
                {
                    if (_xmlFileService.TryLoad(xmlFilePath, out XDocument xml))
                    {
                        modelWasUpdated = UpdateSettings(xml);
                        result = XmlUtils.DeserializeFromXmlDocument<SettingsModel>(xml);
                        AfterLoading(result);
                    }
                    else if (fileExists)
                    {
                        loadFailedWithExistingFile = true;
                        AnoteFileLog.Warn("Settings", "Could not load existing settings file; refusing to overwrite it with defaults.");
                    }
                }
                catch (Exception ex)
                {
                    result = null;
                    modelWasUpdated = false;
                    loadFailedWithExistingFile = fileExists;
                    AnoteFileLog.Error("Settings", "Failed to read or deserialize settings file; refusing to overwrite it with defaults", ex);
                }

                // Create default settings if result is still null
                if (result == null)
                {
                    result = new SettingsModel();
                    if (!loadFailedWithExistingFile)
                        modelWasUpdated = true;
                }

                // Only persist defaults on a fresh install or when a revision migration succeeded.
                // Never clobber an existing settings file after a transient read or decryption error.
                if (modelWasUpdated)
                    TrySaveSettingsToLocalDevice(result);

                if (!loadFailedWithExistingFile)
                    _cachedSettings = result;
                return result;
            }
        }

        /// <inheritdoc/>
        public bool TrySaveSettingsToLocalDevice(SettingsModel model)
        {
            lock (FileLock)
            {
                try
                {
                    BeforeSaving(model);
                    string xmlFilePath = Path.Combine(GetDirectoryPath(), SettingsModel.UserSettingsFileName);
                    bool success = _xmlFileService.TrySerializeAndSave(xmlFilePath, model);
                    if (success)
                        _cachedSettings = model;
                    return success;
                }
                catch (Exception ex)
                {
                    AnoteFileLog.Warn("Settings", "Failed to save settings file", ex);
                    return false;
                }
            }
        }

        /// <inheritdoc/>
        public byte[] TryReadSettingsFile()
        {
            lock (FileLock)
            {
                try
                {
                    string xmlFilePath = Path.Combine(GetDirectoryPath(), SettingsModel.UserSettingsFileName);
                    if (!File.Exists(xmlFilePath))
                        return null;
                    return File.ReadAllBytes(xmlFilePath);
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        /// <inheritdoc/>
        public bool TryReplaceSettingsFile(byte[] content)
        {
            if (content == null || content.Length == 0)
                return false;

            lock (FileLock)
            {
                try
                {
                    string xmlFilePath = Path.Combine(GetDirectoryPath(), SettingsModel.UserSettingsFileName);
                    new AtomicFileWriter { MinValidFileSize = 16 }.Write(
                        xmlFilePath,
                        stream => stream.Write(content, 0, content.Length));
                    _cachedSettings = null;
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <inheritdoc/>
        public void ClearCache()
        {
            _cachedSettings = null;
        }

        /// <summary>
        /// Sub classes should override this method to change the directory, where the config is stored.
        /// </summary>
        /// <returns>The full directory path for storing the config.</returns>
        protected abstract string GetDirectoryPath();

        /// <summary>
        /// Updates previous versions of the config to the current one.
        /// </summary>
        /// <param name="xml">XML document to update.</param>
        /// <returns>Returns true if an update was done, otherwise false.</returns>
        protected bool UpdateSettings(XDocument xml)
        {
            XElement root = xml.Root;

            // A missing revision attribute means revision 1
            XAttribute revisionAttribute = root.Attribute("revision");
            if (revisionAttribute == null)
            {
                revisionAttribute = new XAttribute("revision", 1);
                root.Add(revisionAttribute);
            }
            int oldRevision = int.Parse(revisionAttribute.Value);

            // Check for necessary update steps
            if (oldRevision <= 1)
                UpdateSettingsFrom1To2(root);
            if (oldRevision <= 2)
                UpdateSettingsFrom2To3(root);

            bool updated = oldRevision < SettingsModel.NewestSupportedRevision;
            if (updated)
                root.SetAttributeValue("revision", SettingsModel.NewestSupportedRevision);
            return updated;
        }

        /// <summary>
        /// Converts the XML document which contains a version 1 config, to a version 2 config.
        /// </summary>
        /// <param name="root">Root node of the XML document.</param>
        protected virtual void UpdateSettingsFrom1To2(XElement root)
        {
            XElement cloudStorageSettings = root.Element("cloud_storage");
            if (cloudStorageSettings != null)
            {
                XElement cloudStorageAccountElement = new XElement("cloud_storage_account");

                XElement cloudTypeElement = cloudStorageSettings.Element("cloud_type");
                cloudStorageAccountElement.Add(new XElement("cloud_type", cloudTypeElement.Value));

                XElement urlElement = cloudStorageSettings.Element("cloud_url");
                if (urlElement != null)
                    cloudStorageAccountElement.Add(new XElement("url", urlElement.Value));

                XElement userElement = cloudStorageSettings.Element("cloud_username");
                if (userElement != null)
                    cloudStorageAccountElement.Add(new XElement("username", userElement.Value));

                // The attribute "cloud_password" is protected and can be converted only by a
                // platform specific implementation by overriding this method.
                root.AddFirst(cloudStorageAccountElement);
            }
        }

        /// <summary>
        /// Converts the XML document which contains a version 2 config, to a version 3 config.
        /// </summary>
        /// <param name="root">Root node of the XML document.</param>
        protected virtual void UpdateSettingsFrom2To3(XElement root)
        {
            XElement cloudStorageAcount = root.Element("cloud_storage_account");
            if (cloudStorageAcount != null)
            {
                XElement cloudStorageCredentialsElement = new XElement("cloud_storage_credentials");

                XElement cloudTypeElement = cloudStorageAcount.Element("cloud_type");
                if (cloudTypeElement != null)
                    cloudStorageCredentialsElement.Add(new XElement("cloud_storage_id", cloudTypeElement.Value.ToLowerInvariant()));

                XElement userElement = cloudStorageAcount.Element("username");
                if (userElement != null)
                    cloudStorageCredentialsElement.Add(new XElement("username", EncryptProperty(userElement.Value)));

                XElement passwordElement = cloudStorageAcount.Element("protected_password");
                if (passwordElement != null)
                {
                    byte[] passwordBytes = _dataProtectionService.Unprotect(passwordElement.Value);
                    SecureString password = SecureStringExtensions.BytesToSecureString(passwordBytes, Encoding.Unicode);
                    cloudStorageCredentialsElement.Add(new XElement("password", EncryptProperty(password.SecureStringToString())));
                }

                XElement urlElement = cloudStorageAcount.Element("url");
                if (urlElement != null)
                    cloudStorageCredentialsElement.Add(new XElement("url", urlElement.Value));

                XElement accessTokenElement = cloudStorageAcount.Element("oauth_access_token");
                if (accessTokenElement != null)
                    cloudStorageCredentialsElement.Add(new XElement("access_token", EncryptProperty(accessTokenElement.Value)));

                root.AddFirst(cloudStorageCredentialsElement);
            }
        }

        /// <summary>
        /// Sub classes can optionally override this method to edit the model before it is saved to
        /// the file system.
        /// </summary>
        /// <param name="settings">The settings model which will be stored.</param>
        protected virtual void BeforeSaving(SettingsModel settings)
        {
            EncryptCredentialsPreservingUndecryptable(settings.Credentials);
            settings.SerializeableBookySyncPassword = EncryptOrPreserve(settings.BookySyncPassword, settings.SerializeableBookySyncPassword);
            settings.SerializeableFileWebdavPassword = EncryptOrPreserve(settings.FileWebdavPassword, settings.SerializeableFileWebdavPassword);
            settings.SerializeableSocks5Password = EncryptOrPreserve(settings.Socks5Password, settings.SerializeableSocks5Password);
            settings.SerializeableManualBackupPassword = EncryptOrPreserve(settings.ManualBackupPassword, settings.SerializeableManualBackupPassword);
            if (settings.CloudFileLocations != null)
            {
                foreach (CloudFileLocationModel location in settings.CloudFileLocations)
                {
                    if (location == null)
                        continue;
                    location.SerializeablePassword = EncryptOrPreserve(location.Password, location.SerializeablePassword);
                    EncryptCredentialsPreservingUndecryptable(location.CloudCredentials);
                }
            }
        }

        /// <summary>
        /// Sub classes can optionally override this method to edit the model after it has been
        /// loaded from the file system.
        /// </summary>
        /// <param name="settings">The settings model which was loaded.</param>
        protected virtual void AfterLoading(SettingsModel settings)
        {
            settings.Credentials?.DecryptAfterDeserialization(cipher => TryDecryptProperty(cipher, "Credentials"));
            if (!string.IsNullOrEmpty(settings.SerializeableBookySyncPassword))
                settings.BookySyncPassword = TryDecryptProperty(settings.SerializeableBookySyncPassword, nameof(settings.BookySyncPassword));
            if (!string.IsNullOrEmpty(settings.SerializeableFileWebdavPassword))
                settings.FileWebdavPassword = TryDecryptProperty(settings.SerializeableFileWebdavPassword, nameof(settings.FileWebdavPassword));
            if (!string.IsNullOrEmpty(settings.SerializeableSocks5Password))
                settings.Socks5Password = TryDecryptProperty(settings.SerializeableSocks5Password, nameof(settings.Socks5Password));
            if (!string.IsNullOrEmpty(settings.SerializeableManualBackupPassword))
                settings.ManualBackupPassword = TryDecryptProperty(settings.SerializeableManualBackupPassword, nameof(settings.ManualBackupPassword));
            if (settings.CloudFileLocations != null)
            {
                foreach (CloudFileLocationModel location in settings.CloudFileLocations)
                {
                    if (location == null)
                        continue;
                    if (!string.IsNullOrEmpty(location.SerializeablePassword))
                        location.Password = TryDecryptProperty(location.SerializeablePassword, "CloudFileLocation.Password");
                    location.CloudCredentials?.DecryptAfterDeserialization(cipher => TryDecryptProperty(cipher, "CloudFileLocation.CloudCredentials"));
                }
            }

            if (!settings.RememberLastTagFilter)
                settings.FilterTags = null;
        }

        private string EncryptOrPreserve(string plainText, string existingCipherText)
        {
            if (!string.IsNullOrEmpty(plainText))
            {
                if (existingCipherText != null)
                    _undecryptableCiphertexts.Remove(existingCipherText);
                return EncryptProperty(plainText);
            }

            if (!string.IsNullOrEmpty(existingCipherText) && _undecryptableCiphertexts.Contains(existingCipherText))
                return existingCipherText;

            return null;
        }

        private void EncryptCredentialsPreservingUndecryptable(SerializeableCloudStorageCredentials credentials)
        {
            if (credentials == null)
                return;

            string prevAccessToken = credentials.SerializeableAccessToken;
            string prevRefreshToken = credentials.SerializeableRefreshToken;
            string prevUsername = credentials.SerializeableUsername;
            string prevPassword = credentials.SerializeablePassword;

            credentials.EncryptBeforeSerialization(EncryptProperty);

            credentials.SerializeableAccessToken = RestoreIfUndecryptable(credentials.SerializeableAccessToken, prevAccessToken);
            credentials.SerializeableRefreshToken = RestoreIfUndecryptable(credentials.SerializeableRefreshToken, prevRefreshToken);
            credentials.SerializeableUsername = RestoreIfUndecryptable(credentials.SerializeableUsername, prevUsername);
            credentials.SerializeablePassword = RestoreIfUndecryptable(credentials.SerializeablePassword, prevPassword);
        }

        private string RestoreIfUndecryptable(string newCipherText, string previousCipherText)
        {
            if (newCipherText == null && !string.IsNullOrEmpty(previousCipherText) && _undecryptableCiphertexts.Contains(previousCipherText))
                return previousCipherText;
            if (newCipherText != null && previousCipherText != null)
                _undecryptableCiphertexts.Remove(previousCipherText);
            return newCipherText;
        }

        private string EncryptProperty(string plainText)
        {
            return (plainText == null) ? null : _dataProtectionService.Protect(Encoding.UTF8.GetBytes(plainText));
        }

        private string TryDecryptProperty(string cipherText, string fieldName)
        {
            if (cipherText == null)
                return null;

            try
            {
                byte[] plainBytes = _dataProtectionService.Unprotect(cipherText);
                return plainBytes == null ? null : Encoding.UTF8.GetString(plainBytes);
            }
            catch (Exception ex)
            {
                _undecryptableCiphertexts.Add(cipherText);
                AnoteFileLog.Warn("Settings", "Could not decrypt setting '" + fieldName + "'; keeping remaining settings intact", ex);
                return null;
            }
        }
    }
}
