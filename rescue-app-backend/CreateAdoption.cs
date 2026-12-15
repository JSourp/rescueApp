using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Mail;
using Azure.Storage.Blobs;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using rescueApp.Data;
using rescueApp.Models;

// Alias for Http Trigger type
using AzureFuncHttp = Microsoft.Azure.Functions.Worker.Http;

namespace rescueApp
{
    public class CreateAdoption
    {
        private readonly AppDbContext _dbContext;
        private readonly ILogger<CreateAdoption> _logger;
        private readonly string _auth0Domain = Environment.GetEnvironmentVariable("AUTH0_ISSUER_BASE_URL") ?? string.Empty;
        private readonly string _auth0Audience = Environment.GetEnvironmentVariable("AUTH0_AUDIENCE") ?? string.Empty;
        private static ConfigurationManager<OpenIdConnectConfiguration>? _configManager;
        private static TokenValidationParameters? _validationParameters;

        public CreateAdoption(AppDbContext dbContext, ILogger<CreateAdoption> logger)
        {
            _dbContext = dbContext;
            _logger = logger;
        }

        [Function("CreateAdoption")]
        public async Task<AzureFuncHttp.HttpResponseData> Run(
            // Security is handled by internal Auth0 Bearer token validation and role-based authorization.
            [HttpTrigger(AuthorizationLevel.Anonymous, "POST", Route = "adoptions")]
            AzureFuncHttp.HttpRequestData req)
        {
            _logger.LogInformation("C# HTTP trigger function processed CreateAdoption request.");

            User? currentUser;
            ClaimsPrincipal? principal;
            string? auth0UserId = null;

            // --- 1. Authentication & Authorization ---
            try
            {
                // --- Token Validation ---
                principal = await ValidateTokenAndGetPrincipal(req);
                if (principal == null)
                {
                    _logger.LogWarning("CreateAdoption: Token validation failed.");
                    return await CreateErrorResponse(req, HttpStatusCode.Unauthorized, "Invalid or missing token.");
                }

                auth0UserId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(auth0UserId))
                {
                    _logger.LogError("CreateAdoption: 'sub' (NameIdentifier) claim missing from token.");
                    return await CreateErrorResponse(req, HttpStatusCode.Forbidden, "User identifier missing from token.");
                }

                _logger.LogInformation("Token validation successful for user ID (sub): {Auth0UserId}", auth0UserId);

                // Fetch user from DB based on validated Auth0 ID
                currentUser = await _dbContext.Users.FirstOrDefaultAsync(u => u.ExternalProviderId == auth0UserId);

                if (currentUser == null || !currentUser.IsActive)
                {
                    _logger.LogWarning("User not found in DB or inactive for external ID: {ExternalId}", auth0UserId);
                    return await CreateErrorResponse(req, HttpStatusCode.Forbidden, "User not authorized or inactive.");
                }

                // Check Role - Admins or Staff can finalize an adoption
                var allowedRoles = new[] { "Admin", "Staff" }; // Case-sensitive match with DB role
                if (!allowedRoles.Contains(currentUser.Role))
                {
                    _logger.LogWarning("User Role '{UserRole}' not authorized to finalize an adoption. UserID: {UserId}", currentUser.Role, currentUser.Id);
                    return await CreateErrorResponse(req, HttpStatusCode.Forbidden, "Permission denied to finalize an adoption.");
                }

                _logger.LogInformation("User {UserId} with role {UserRole} authorized to finalize an adoption.", currentUser.Id, currentUser.Role);

            }
            catch (Exception ex) // Catch potential exceptions during auth/authz
            {
                _logger.LogError(ex, "Error during authentication/authorization in CreateAnimal.");
                return await CreateErrorResponse(req, HttpStatusCode.InternalServerError, "Authentication/Authorization error.");
            }

            // --- 2. Deserialize & Validate Request Body ---
            string requestBody = string.Empty; // Initialize outside try
            CreateAdoptionRequest? adoptionRequest;
            try
            {
                requestBody = await new StreamReader(req.Body).ReadToEndAsync();
                if (string.IsNullOrEmpty(requestBody)) return await CreateErrorResponse(req, HttpStatusCode.BadRequest, "Request body required.");

                adoptionRequest = JsonSerializer.Deserialize<CreateAdoptionRequest>(requestBody, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                // Honeypot check first
                if (adoptionRequest != null && !string.IsNullOrEmpty(adoptionRequest.Botcheck))
                {
                    _logger.LogWarning("Bot submission detected via honeypot field in CreateAdoption.");
                    return req.CreateResponse(HttpStatusCode.OK); // Return OK to not alert bot
                }

                // Use Data Annotations for Validation
                var validationResults = new List<ValidationResult>();
                var validationContext = new ValidationContext(adoptionRequest!, serviceProvider: null, items: null);
                bool isValid = Validator.TryValidateObject(adoptionRequest!, validationContext, validationResults, validateAllProperties: true);

                if (!isValid || adoptionRequest == null)
                {
                    string errors = string.Join("; ", validationResults.Select(vr => $"{(vr.MemberNames.FirstOrDefault() ?? "Request")}: {vr.ErrorMessage}"));
                    _logger.LogWarning("CreateAdoption request body validation failed. Validation Errors: [{ValidationErrors}]. Body Preview: {BodyPreview}", errors, requestBody.Substring(0, Math.Min(requestBody.Length, 500)));
                    return await CreateErrorResponse(req, HttpStatusCode.BadRequest, $"Invalid adoption data: {errors}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error deserializing or validating CreateAnimal request body.");
                return await CreateErrorResponse(req, HttpStatusCode.BadRequest, "Invalid request format or data.");
            }
            if (adoptionRequest == null)
            {
                /* Should be caught above, but defensive check */
                return await CreateErrorResponse(req, HttpStatusCode.BadRequest, "Invalid request data.");
            }


            // --- 3. Database Transaction ---
            using var transaction = await _dbContext.Database.BeginTransactionAsync();
            try
            {
                // Check if an Application ID was provided
                if (adoptionRequest.AdoptionApplicationId.HasValue)
                {
                    var app = await _dbContext.AdoptionApplications.FindAsync(adoptionRequest.AdoptionApplicationId.Value);
                    if (app == null) return await CreateErrorResponse(req, HttpStatusCode.NotFound, "Application not found.");

                    // Only pending or approved applications may be used to finalize an adoption.
                    if (app.Status != "Pending Review" && app.Status != "Approved")
                    {
                        await transaction.RollbackAsync();
                        return await CreateErrorResponse(req, HttpStatusCode.Conflict, "Only pending review or approved applications can be used to finalize an adoption.");
                    }

                    // Hydrate the request object with application data
                    adoptionRequest.AdopterFirstName = app.FirstName;
                    adoptionRequest.AdopterLastName = app.LastName;
                    adoptionRequest.AdopterEmail = app.PrimaryEmail;
                    adoptionRequest.AdopterPrimaryPhone = app.PrimaryPhone;
                    adoptionRequest.AdopterPrimaryPhoneType = app.PrimaryPhoneType;
                    adoptionRequest.AdopterStreetAddress = app.StreetAddress;
                    adoptionRequest.AdopterCity = app.City;
                    adoptionRequest.AdopterStateProvince = app.StateProvince;
                    adoptionRequest.AdopterZipPostalCode = app.ZipPostalCode;
                    adoptionRequest.SpousePartnerRoommate = app.SpousePartnerRoommate;
                }

                // Validation: Now that fields are filled (either by user or by hydration), validate them
                var validationResults = new List<ValidationResult>();
                var validationContext = new ValidationContext(adoptionRequest, serviceProvider: null, items: null);
                if (!Validator.TryValidateObject(adoptionRequest, validationContext, validationResults, true))
                {
                    string errors = string.Join("; ", validationResults.Select(vr => $"{vr.MemberNames.FirstOrDefault()}: {vr.ErrorMessage}"));
                    await transaction.RollbackAsync(); // Always rollback on validation failure
                    return await CreateErrorResponse(req, HttpStatusCode.BadRequest, $"Invalid adoption data: {errors}");
                }

                // 4. Find Animal & Check Status
                var animalToAdopt = await _dbContext.Animals.FindAsync(adoptionRequest.AnimalId);
                if (animalToAdopt == null)
                {
                    _logger.LogWarning("Animal not found for adoption. Animal Id: {animal_id}", adoptionRequest.AnimalId);
                    await transaction.RollbackAsync(); // Rollback before returning error
                    return req.CreateResponse(HttpStatusCode.NotFound);
                }

                var adoptableStatuses = new List<string> { "Available", "Available - In Foster", "Adoption Pending" };
                if (animalToAdopt!.AdoptionStatus == null || !adoptableStatuses.Contains(animalToAdopt.AdoptionStatus))
                {
                    _logger.LogWarning("Animal not found for adoption. Animal ID: {animal_id}", adoptionRequest.AnimalId);
                    await transaction.RollbackAsync(); // Rollback before returning error
                    return req.CreateResponse(HttpStatusCode.NotFound);
                }

                // Ensure currentUser is not null before accessing id
                if (currentUser == null)
                {
                    // This case should ideally be caught by earlier checks, but defensive programming
                    return await CreateErrorResponse(req, HttpStatusCode.InternalServerError, "Current user context lost.");
                }

                // 5. Get or Create the Adopter
                // Because the adoptionRequest is already fully populated (either manually or via the Application ID above),
                // we can just pass it straight into the helper. It will automatically find the existing user by email
                // or create a new one if they don't exist!
                var adopter = await FindOrCreateAdopterAsync(adoptionRequest, currentUser.Id);
                if (adopter == null) throw new Exception("Failed to process adopter.");

                // 6. Check Active Adoption History
                bool alreadyActivelyAdopted = await _dbContext.AdoptionHistories
                    .AnyAsync(ah => ah.AnimalId == adoptionRequest.AnimalId && ah.ReturnDate == null);
                if (alreadyActivelyAdopted)
                {
                    // Create more specific message
                    string conflictMessage = $"Cannot finalize: '{animalToAdopt.Name ?? "Animal"}' (ID: {adoptionRequest.AnimalId}) already has an active adoption record where a return has not been logged.";
                    _logger.LogWarning(conflictMessage);
                    await transaction.RollbackAsync();
                    // Send specific message back in the error response
                    return await CreateErrorResponse(req, HttpStatusCode.Conflict, conflictMessage);
                }


                // 7. Update Animal's Status and Clear Foster ---
                animalToAdopt.AdoptionStatus = "Adopted"; // Set to Adopted
                if (animalToAdopt.CurrentFosterUserId != null)
                {
                    _logger.LogInformation("Animal ID {AnimalId} is being adopted. Clearing CurrentFosterUserId {FosterId}.",
                        animalToAdopt.Id, animalToAdopt.CurrentFosterUserId);
                    animalToAdopt.CurrentFosterUserId = null; // Clear foster ID
                }
                animalToAdopt.UpdatedByUserId = currentUser!.Id; // Audit who finalized adoption
                animalToAdopt.DateUpdated = DateTime.UtcNow; // Or rely on DB trigger


                // 8. Create AdoptionHistory Record
                var utcNow = DateTime.UtcNow;
                var newAdoptionRecord = new AdoptionHistory
                {
                    AnimalId = animalToAdopt.Id,
                    Adopter = adopter, // Assign the Adopter object directly
                    AdoptionDate = adoptionRequest.AdoptionDate.HasValue
                                    ? DateTime.SpecifyKind(adoptionRequest.AdoptionDate.Value, DateTimeKind.Utc)
                                    : utcNow,
                    ReturnDate = null,
                    Notes = adoptionRequest.Notes,
                    CreatedByUserId = currentUser!.Id,
                    UpdatedByUserId = currentUser!.Id,
                };
                _dbContext.AdoptionHistories.Add(newAdoptionRecord);


                // 9. Save ALL Changes ONCE
                // Approve pending applications without overwriting existing approval information.
                if (adoptionRequest.AdoptionApplicationId.HasValue)
                {
                    var applicationToUpdate = await _dbContext.AdoptionApplications.FindAsync(adoptionRequest.AdoptionApplicationId.Value);
                    if (applicationToUpdate != null && applicationToUpdate.Status == "Pending Review")
                    {
                        applicationToUpdate.Status = "Approved";
                        applicationToUpdate.ReviewedByUserId = currentUser.Id;
                        applicationToUpdate.ReviewDate = DateTime.UtcNow;
                    }
                }
                await _dbContext.SaveChangesAsync();


                // 10. Email documents to Adopter
                try
                {
                    if (!string.IsNullOrEmpty(adoptionRequest.AdopterEmail))
                    {
                        _logger.LogInformation("Preparing to send Finalize Adoption email to {Email}...", adoptionRequest.AdopterEmail);

                        // 1. Fetch the documents for this animal from the database
                        var animalDocs = await _dbContext.AnimalDocuments
                            .Where(d => d.AnimalId == adoptionRequest.AnimalId)
                            .ToListAsync();

                        string smtpHost = Environment.GetEnvironmentVariable("SMTP_HOST") ?? "smtp-relay.brevo.com";
                        int smtpPort = int.Parse(Environment.GetEnvironmentVariable("SMTP_PORT") ?? "587");
                        string smtpUser = Environment.GetEnvironmentVariable("SMTP_USERNAME") ?? "";
                        string smtpPass = Environment.GetEnvironmentVariable("SMTP_PASSWORD") ?? "";
                        string blobConnStr = Environment.GetEnvironmentVariable("AzureBlobStorageConnectionString") ?? "";

                        using (var message = new MailMessage())
                        {
                            message.From = new MailAddress("contact@scars-az.com", "SCARS Adoption Team");
                            message.To.Add(new MailAddress(adoptionRequest.AdopterEmail));
                            message.CC.Add(new MailAddress("contact@scars-az.com"));
                            message.Subject = "Adoption Finalized! Welcome to the SCARS family.";

                            // Build the email body based on whether there are attachments
                            string bodyHtml = $@"
                                <p>Congratulations on finalizing your adoption!</p>
                                <p>We are so incredibly thrilled for you and your new family member.</p>";

                            if (animalDocs.Any())
                            {
                                bodyHtml += "<p>For your convenience and records, we have attached the medical and rescue documents we have on file for the latest addition to your family.</p>";
                            }

                            bodyHtml += @"
                                <br><br>
                                <p>As a growing rescue, word of mouth is our superpower. If you had a great experience adopting with us, would you mind taking 60 seconds to leave a Google review? Your review helps other adopters find us, builds trust in our mission, and directly helps more animals find their forever homes!</p>
                                <p style='text-align: center; margin: 30px 0;'>
                                    <a href=""https://g.page/r/CbsdeYY2vfnMEBM/review""
                                        style=""
                                            color: #FFFFFF;
                                            background-color: #53723e;
                                            border-radius: 0.375rem;
                                            box-shadow: 0 1px 2px 0 rgba(0,0,0,0.05);
                                            padding: 0.75rem 1.25rem;
                                            font-weight: 500;
                                            font-size: 1.125rem;
                                            text-decoration: none;
                                            display: inline-block;
                                            border: none;
                                            cursor: pointer;
                                            min-width: 200px;
                                            max-width: 320px;
                                            width: 100%;
                                        ""
                                        role=""button""
                                        aria-label=""Leave a Google Review""
                                        >
                                        Leave a Google Review
                                    </a>
                                </p>
                                <p>Thank you for being part of the SCARS family. Give your new family member some extra love from us today!</p>";

                            message.Body = bodyHtml;
                            message.IsBodyHtml = true;

                            var streamsToDispose = new List<Stream>();

                            // 2. Download and attach each file (if any exist)
                            if (animalDocs.Any() && !string.IsNullOrEmpty(blobConnStr))
                            {
                                var blobServiceClient = new BlobServiceClient(blobConnStr);
                                var containerClient = blobServiceClient.GetBlobContainerClient("animal-documents");

                                foreach (var doc in animalDocs)
                                {
                                    // Use BlobName to fetch from Azure, but FileName for the email attachment
                                    var blobClient = containerClient.GetBlobClient(doc.BlobName);

                                    if (await blobClient.ExistsAsync())
                                    {
                                        var downloadInfo = await blobClient.DownloadStreamingAsync();

                                        // Defaulting to application/pdf, but the recipient's computer will open it based on the extension in doc.FileName
                                        var attachment = new Attachment(downloadInfo.Value.Content, doc.FileName, "application/pdf");
                                        message.Attachments.Add(attachment);

                                        streamsToDispose.Add(downloadInfo.Value.Content);
                                    }
                                    else
                                    {
                                        _logger.LogWarning("Could not find blob {BlobName} in Azure to attach.", doc.BlobName);
                                    }
                                }
                            }

                            // 3. Send the email
                            using (var client = new SmtpClient(smtpHost, smtpPort))
                            {
                                client.EnableSsl = true;
                                client.Credentials = new NetworkCredential(smtpUser, smtpPass);
                                await client.SendMailAsync(message);
                            }

                            // 4. Clean up streams
                            foreach (var stream in streamsToDispose)
                            {
                                stream.Dispose();
                            }

                            _logger.LogInformation("Successfully emailed adoption confirmation to {Email}", adoptionRequest.AdopterEmail);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Adoption was finalized, but failed to send the confirmation email.");
                }


                // 11. Commit Transaction
                await transaction.CommitAsync();

                _logger.LogInformation("Successfully recorded adoption for Animal ID: {animal_id}. Adopter ID: {adopter_id}, History ID: {HistoryId}",
                    animalToAdopt.Id,
                    adopter.Id,
                    newAdoptionRecord.Id);

                // 12. Create Success Response using a DTO ---
                var response = req.CreateResponse(HttpStatusCode.Created);
                response.Headers.Add("Location", $"/api/adoptionhistory/{newAdoptionRecord.Id}"); // Location of new resource

                // 13. Create a simple object/DTO to return, avoiding potential cycles
                var responseDto = new
                {
                    id = newAdoptionRecord.Id,
                    animalId = newAdoptionRecord.AnimalId,
                    adopterId = newAdoptionRecord.AdopterId,
                    adoptionDate = newAdoptionRecord.AdoptionDate
                };

                // Define serialization options
                var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

                // Manually serialize DTO and use WriteStringAsync ---
                var jsonPayload = JsonSerializer.Serialize(responseDto, jsonOptions);
                response.Headers.Add("Content-Type", "application/json; charset=utf-8"); // Set Content-Type
                await response.WriteStringAsync(jsonPayload); // Write the JSON string

                return response; // Return the successful response
            }
            catch (Exception ex)
            {
                // This catch block should now only catch errors during the transaction itself
                if (transaction != null && transaction.GetDbTransaction().Connection != null)
                {
                    try { await transaction.RollbackAsync(); } catch (Exception rbEx) { _logger.LogError(rbEx, "Error during transaction rollback."); }
                }
                // Log the actual exception from the try block
                _logger.LogError(ex, "Error processing adoption transaction for Animal ID: {animal_id}. ExceptionType: {ExType}, Message: {ExMsg}, InnerMsg: {InnerMsg}",
                    adoptionRequest?.AnimalId ?? -1, ex.GetType().FullName, ex.Message, ex.InnerException?.Message ?? "N/A");
                return await CreateErrorResponse(req, HttpStatusCode.InternalServerError, "An internal error occurred while finalizing the adoption.");
            }
        }


        // --- Helper Method: Find Or Create Adopter ---
        private async Task<Adopter?> FindOrCreateAdopterAsync(CreateAdoptionRequest reqData, Guid? currentUserId)
        {
            // Use snake_case DTO property, ensure not null after validation
            var inputEmail = reqData.AdopterEmail!;
            var adopterEmailLower = inputEmail.ToLower();
            var utcNow = DateTime.UtcNow;

            _logger.LogInformation("Attempting to find adopter case-insensitively with email: {Email}", inputEmail);

            var existingAdopter = await _dbContext.Adopters
                .FirstOrDefaultAsync(a => EF.Functions.ILike(a.AdopterEmail, inputEmail));

            if (existingAdopter != null)
            {
                _logger.LogInformation("Found existing adopter by email. Adopter Id: {adopter_id}", existingAdopter.Id);

                // Compare Model.snake_case with DTO.snake_case
                bool changed = false;
                if (existingAdopter.AdopterFirstName != reqData.AdopterFirstName) { existingAdopter.AdopterFirstName = reqData.AdopterFirstName!; changed = true; }
                if (existingAdopter.AdopterLastName != reqData.AdopterLastName) { existingAdopter.AdopterLastName = reqData.AdopterLastName!; changed = true; }
                if (existingAdopter.AdopterPrimaryPhone != reqData.AdopterPrimaryPhone) { existingAdopter.AdopterPrimaryPhone = reqData.AdopterPrimaryPhone!; changed = true; }
                if (existingAdopter.AdopterPrimaryPhoneType != reqData.AdopterPrimaryPhoneType) { existingAdopter.AdopterPrimaryPhoneType = reqData.AdopterPrimaryPhoneType!; changed = true; }
                if (existingAdopter.AdopterStreetAddress != reqData.AdopterStreetAddress) { existingAdopter.AdopterStreetAddress = reqData.AdopterStreetAddress!; changed = true; }
                if (existingAdopter.AdopterCity != reqData.AdopterCity) { existingAdopter.AdopterCity = reqData.AdopterCity!; changed = true; }
                if (existingAdopter.AdopterStateProvince != reqData.AdopterStateProvince) { existingAdopter.AdopterStateProvince = reqData.AdopterStateProvince!; changed = true; }
                if (existingAdopter.AdopterZipPostalCode != reqData.AdopterZipPostalCode) { existingAdopter.AdopterZipPostalCode = reqData.AdopterZipPostalCode!; changed = true; }
                if (existingAdopter.AdopterSecondaryPhone != reqData.AdopterSecondaryPhone) { existingAdopter.AdopterSecondaryPhone = reqData.AdopterSecondaryPhone; changed = true; } // Nullable
                if (existingAdopter.AdopterSecondaryPhoneType != reqData.AdopterSecondaryPhoneType) { existingAdopter.AdopterSecondaryPhoneType = reqData.AdopterSecondaryPhoneType; changed = true; } // Nullable
                if (existingAdopter.SpousePartnerRoommate != reqData.SpousePartnerRoommate) { existingAdopter.SpousePartnerRoommate = reqData.SpousePartnerRoommate; changed = true; } // Nullable
                if (existingAdopter.AdopterAptUnit != reqData.AdopterAptUnit) { existingAdopter.AdopterAptUnit = reqData.AdopterAptUnit; changed = true; } // Nullable

                if (changed)
                {
                    _logger.LogInformation("Updating existing adopter info for Adopter Id: {adopter_id}", existingAdopter.Id);
                    // Set Updated By User ID when changes are detected
                    existingAdopter.UpdatedByUserId = currentUserId;
                }

                return existingAdopter;
            }
            else
            {
                _logger.LogInformation("Creating new adopter record for email: {Email}", reqData.AdopterEmail);
                var newAdopter = new Adopter
                {
                    // Map snake_case DTO to snake_case Model (use ! safely after validation)
                    AdopterFirstName = reqData.AdopterFirstName!,
                    AdopterLastName = reqData.AdopterLastName!,
                    AdopterEmail = reqData.AdopterEmail!,
                    AdopterPrimaryPhone = reqData.AdopterPrimaryPhone!,
                    AdopterPrimaryPhoneType = reqData.AdopterPrimaryPhoneType!,
                    AdopterStreetAddress = reqData.AdopterStreetAddress!,
                    AdopterCity = reqData.AdopterCity!,
                    AdopterStateProvince = reqData.AdopterStateProvince!,
                    AdopterZipPostalCode = reqData.AdopterZipPostalCode!,
                    AdopterSecondaryPhone = reqData.AdopterSecondaryPhone,
                    AdopterSecondaryPhoneType = reqData.AdopterSecondaryPhoneType,
                    SpousePartnerRoommate = reqData.SpousePartnerRoommate,
                    AdopterAptUnit = reqData.AdopterAptUnit,
                    CreatedByUserId = currentUserId,
                    UpdatedByUserId = currentUserId,
                    Notes = null,
                };
                _dbContext.Adopters.Add(newAdopter);

                return newAdopter;
            }
        }

        // --- Token Validation Logic shared helper/service ---
        private async Task<ClaimsPrincipal?> ValidateTokenAndGetPrincipal(AzureFuncHttp.HttpRequestData req)
        {
            _logger.LogInformation("Validating token...");

            // 1. Get Token from Header
            if (!req.Headers.TryGetValues("Authorization", out var authHeaders) || !authHeaders.Any())
            {
                _logger.LogWarning("ValidateTokenAndGetPrincipal: Missing Authorization header.");
                return null;
            }

            string bearerToken = authHeaders.First();
            if (!bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("ValidateTokenAndGetPrincipal: Invalid Authorization header format.");
                return null;
            }

            string token = bearerToken.Substring("Bearer ".Length).Trim();

            // 2. Initialize Validation Parameters if needed
            if (_validationParameters == null && !string.IsNullOrEmpty(_auth0Domain) && !string.IsNullOrEmpty(_auth0Audience))
            {
                _configManager ??= new ConfigurationManager<OpenIdConnectConfiguration>(
                    $"{_auth0Domain}.well-known/openid-configuration",
                    new OpenIdConnectConfigurationRetriever(),
                    new HttpDocumentRetriever());

                var discoveryDocument = await _configManager.GetConfigurationAsync(default);
                var signingKeys = discoveryDocument.SigningKeys;

                _validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = _auth0Domain,
                    ValidateAudience = true,
                    ValidAudience = _auth0Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKeys = signingKeys,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(1) // Allow for small clock differences
                };

                _logger.LogInformation("Initialized TokenValidationParameters...");
            }
            else if (_validationParameters == null)
            {
                _logger.LogError("Auth0 Domain or Audience configuration missing, cannot validate token.");
                return null;
            }

            // 3. Validate Token
            try
            {
                var handler = new JwtSecurityTokenHandler();
                var validationResult = await handler.ValidateTokenAsync(token, _validationParameters);

                if (!validationResult.IsValid)
                {
                    _logger.LogWarning("Token validation failed: {ExceptionMessage}", validationResult.Exception?.Message ?? "Unknown validation error");
                    return null;
                }

                if (validationResult.ClaimsIdentity == null)
                {
                    _logger.LogError("Token validation succeeded but ClaimsIdentity is null.");
                    return null;
                }

                _logger.LogInformation("Token validation successful.");
                return new ClaimsPrincipal(validationResult.ClaimsIdentity);
            }
            catch (Exception ex)
            {
                _logger.LogError("Error during token validation: {Message}", ex.Message);
                return null;
            }
        }

        // Helper for creating error responses
        private async Task<AzureFuncHttp.HttpResponseData> CreateErrorResponse(
            AzureFuncHttp.HttpRequestData req,
            HttpStatusCode statusCode,
            string message)
        {
            // Log the error message
            _logger.LogWarning("Creating error response. StatusCode: {StatusCode}, Message: {Message}", statusCode, message);

            // Create the response object
            var response = req.CreateResponse(statusCode);

            // Set the content type to JSON
            response.Headers.Add("Content-Type", "application/json");

            // Build the error response body
            var errorResponse = new
            {
                error = new
                {
                    code = statusCode.ToString(),
                    message = message
                }
            };

            // Serialize the error response to JSON and write it to the response body
            await response.WriteStringAsync(JsonSerializer.Serialize(errorResponse, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // Use camelCase for JSON properties
                WriteIndented = true // Pretty-print the JSON
            }));

            return response;
        }
    }
}
