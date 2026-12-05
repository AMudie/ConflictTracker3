using ConflictChat2.Constants;
using ConflictCommon.Classes.StaticHelpers;
using Microsoft.Recognizers.Text.NumberWithUnit.Chinese;
using Neo4j.Driver;
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Linq;
using System.Net.Http.Json;
using System.Numerics;
using System.Reflection;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using static ConflictChat2.Classes.ConflictQueryClient;
using static ConflictCommon.Classes.StaticHelpers.Neo4jQueryService;
using static Microsoft.Recognizers.Text.DataTypes.TimexExpression.Resolution;
using static System.Net.WebRequestMethods;

namespace ConflictChat2.Classes
{
    public class LLMClient
    {

        private readonly string _modelName;
        private string _systemPrompt = "";
        private readonly ShortTermMemory _shortTermMemory;

        private readonly HttpClient _http = new()
        {
            BaseAddress = new Uri("http://localhost:11434"), //hardcoded for now. 
            Timeout = new TimeSpan(0, 2, 0) //2 mins
        };

        public LLMClient(string modelName, ShortTermMemory stm)
        {
            _modelName = modelName;
            _shortTermMemory = stm;
        }

        public void SetSystemPrompt(string prompt)
        {
            _systemPrompt = prompt;
        }

        /// <summary>
        /// Builds a ChatML prompt for the language model by combining the system prompt, long-term memories, and short-term conversation history. The method constructs a structured prompt that includes the system instructions (if set), any relevant long-term memories, and the recent conversation history with appropriate role tags (e.g., <|user|> and <|assistant|>). This structured format helps guide the model's response generation by providing clear context and instructions. The final prompt ends with an assistant tag to indicate that the model should generate a response as the assistant.
        /// </summary>
        /// <param name="memories"></param>
        /// <returns></returns>
        private string BuildPrompt(bool reduceContextMessages = false, List<string>? facts = null, string? predictions = null)
        {
            var sb = new System.Text.StringBuilder();

            // System message
            if (!string.IsNullOrWhiteSpace(_systemPrompt))
            {
                sb.AppendLine(_systemPrompt);
                sb.AppendLine();
                sb.AppendLine("The current UTC date is: " + DateTime.Now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"));
                sb.AppendLine();
            }

            int? lastNMessages = null;
            if (reduceContextMessages)
            {
                lastNMessages = 3; //get fewer messeges from the short term memory, to reduce the prompt size (useful if the model has a small context window)
            }

            if (facts != null && facts.Count > 0)
            {
                sb.AppendLine("Known facts that may help you answer this query:");
                foreach (string fact in facts)
                {
                    sb.AppendLine($"•{fact}");
                }
            }


            //predictions are the block of text from the ML api (i.e. the lightgbm/chronos2 models):
            if (!string.IsNullOrEmpty(predictions))
            {
                sb.AppendLine(predictions);
                sb.AppendLine("Evaluate if the evidence supports these predictions.");

            }


            if (_shortTermMemory.GetImmutableMessages().Any())
            {
                // Conversation history
                foreach (var (role, content, isSummary) in _shortTermMemory.GetTruncatedMessages(lastNMessages))
                {
                    sb.AppendLine("Previous messages in this conversation follow:");
                    sb.AppendLine();
                    var tag = role switch
                    {
                        "user" => "<|user|>",
                        "assistant" => "<|assistant|>",
                        _ => "<|user|>"
                    };

                    sb.AppendLine(content);
                    sb.AppendLine();
                }
            }

            // The model should now respond as assistant
            sb.AppendLine("<|assistant|>\n");
            sb.AppendLine(); //appent empty line, helps some models understand to start generating

            return sb.ToString();
        }

        /// <summary>
        /// Query the SLM with KG derived facts
        /// </summary>
        /// <param name="kgName">name of the knowledge graph to query   </param>
        /// <param name="userPrompt">User's basic string input</param>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException"></exception>
        //<process>
        //1.User Query
        //2.LLM: Intent + Entity Extraction      
        //3.Backend: Cypher Template Assembly
        //4.Neo4j: Execute Query
        //5.Backend: Relevance Filtering
        //6.LLM: Analysis + Prediction
        //7.Short - term Memory Update
        //8.Final Answer to User
        //</process>
        public async Task<string> AskModelKGRAG(string kgName, string uri, string username, string password, string userPrompt)
        {

            //add the user's query to the STM:
            await _shortTermMemory.AddAsync("user", userPrompt, this);

            //establish intent:
            string intentPrompt = Constants.Constants.systemPromptIntent;
            SetSystemPrompt(intentPrompt);
            string prompt = BuildPrompt();




            // Make the request to the model with up to 4 attempts total
            const int maxAttempts = 4;


            Dictionary<string, object>? json = null;
            HttpResponseMessage response = new HttpResponseMessage();
            string reply = "";
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                response = await _http.PostAsJsonAsync("/api/generate", new
                {
                    model = _modelName,
                    prompt = prompt,
                    stream = false
                });

                response.EnsureSuccessStatusCode();

                json = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();
                reply = json?["response"]?.ToString() ?? "";

                // Check whether the model reply is valid JSON
                //This is not great programming as we're expecting an error here but time is tight. 
                try
                {
                    //For reasons unknow, it also often but not always encases the response in ```json <document> ```. If we remove that it's more likely to parse. 
                    if (reply.StartsWith("```json"))
                    {
                        reply = reply.Replace("```json", "");
                    }

                    if (reply.EndsWith("```"))
                    {
                        reply = reply.Replace("```", "");
                    }


                    JsonDocument.Parse(reply);
                    break;

                }
                catch (JsonException)
                {
                    if (attempt < maxAttempts)
                    {
                        var originalColour = Console.ForegroundColor;

                        try
                        {
                            Console.ForegroundColor = ConsoleColor.DarkGray;
                            Console.WriteLine(
                                $"Attempt {attempt} returned invalid JSON. Retrying...");
                            Console.ResetColor();
                        }
                        finally
                        {
                            Console.ForegroundColor = originalColour;
                        }
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"The model returned invalid JSON after {maxAttempts} attempts.");
                    }
                }
            }

            string intent = "";
            JsonElement root = new JsonElement();
            if (string.IsNullOrWhiteSpace(reply))
            {
                throw new InvalidOperationException("Model's response is blank.");
            }
            else
            {

                //Note that we do not add this response to the STM, it doesn't help anything. 

                //output the response to console (for debugging):
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("ConflictChat: " + json.ToString());
                Console.ResetColor();
                Console.WriteLine();




                var doc = JsonDocument.Parse(reply);
                root = doc.RootElement;
                intent = root.GetProperty("intent").GetString();
                //doc.Dispose();

            }




            if (string.IsNullOrEmpty(intent) || Constants.Constants.QueryTemplates.ContainsKey(intent) == false)
            {
                throw new InvalidOperationException($"Intent {intent} is empty or unrecognised.");
            }
            else
            {

                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"Intent: {intent}");
                Console.ResetColor();

                //Now we need to extract facts from the KG:

                string template = Constants.Constants.QueryTemplates[intent];
                Dictionary<string, object> parameters = new Dictionary<string, object>();
                parameters.Add("actors", root.GetProperty("entities")
             .GetProperty("actors")
             .EnumerateArray()
             .Select(x => x.GetString().Replace("the ", "")) //Model likes to prefix "the..." e.g. "the Muslim Brotherhood", but the actor will be "Muslim Brotherhood".
             .ToList());
                parameters.Add("places", root.GetProperty("entities")
             .GetProperty("places")
             .EnumerateArray()
             .Select(x => x.GetString())
             .ToList());
                parameters.Add("countries", root.GetProperty("entities")
             .GetProperty("countries")
             .EnumerateArray()
             .Select(x => x.GetString())
             .ToList());
                //   parameters.Add("event_ids", root.GetProperty("entities")
                //.GetProperty("event_ids")
                //.EnumerateArray()
                //.Select(x => x.GetString())
                //.ToList());
                parameters.Add("event_summary_fragments", root.GetProperty("entities")
   .GetProperty("event_summary_fragments")
   .EnumerateArray()
   .Select(x => x.GetString())
   .ToList());



                //Date inferrance from the SLM:
                List<string> dates = root.GetProperty("entities")
   .GetProperty("dates")
   .EnumerateArray()
   .Select(x => x.GetString())
   .ToList();
                if (dates.Count == 0)
                {
                    parameters.Add("startDate", new LocalDateTime(2015, 1, 1, 0, 0, 0));
                    parameters.Add("endDate", new LocalDateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day, 0, 0, 0));
                }
                else if (dates.Count == 1)
                {
                    //assume end date only:
                    DateTime ed = DateTime.Parse(dates.First());

                    parameters.Add("endDate", new LocalDateTime(ed.Year, ed.Month, ed.Day, ed.Hour, ed.Minute, ed.Second));
                    parameters.Add("startDate", new LocalDateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day, 0, 0, 0));
                }
                else if (dates.Count == 2)
                {
                    dates = dates.Order().ToList();
                    DateTime sd = DateTime.Parse(dates[0]);
                    DateTime ed = DateTime.Parse(dates[1]);
                    parameters.Add("startDate", new LocalDateTime(sd.Year, sd.Month, sd.Day, sd.Hour, sd.Minute, sd.Second));
                    parameters.Add("endDate", new LocalDateTime(ed.Year, ed.Month, ed.Day, ed.Hour, ed.Minute, ed.Second));
                }
                else
                {
                    parameters.Add("startDate", new LocalDateTime(2015, 01, 01, 0, 0, 0));
                    parameters.Add("endDate", new LocalDateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day, 0, 0, 0));
                }


                string predictions = "";
                if (intent == "predictive_place")
                {
                    if ((parameters["countries"] != null && ((List<string>)parameters["countries"]).Count == 1 &&
                        (parameters["places"] != null && ((List<string>)parameters["places"]).Count == 1) &&
                        (parameters["startDate"] != null))
                       )
                    {
                        Console.ForegroundColor = ConsoleColor.DarkGray;
                        Console.WriteLine("predictive_place intent identified, making predictions (this can take a long time for chronos2 models...)");
                        Console.ResetColor();
                    }


                    ConflictRequest request = new ConflictRequest();

                    request.ModelType = AppSettingsHelper.LoadAppSetting("ConflictQueryInstanceSettings:PredictionModel");
                    request.Restriction = "";

                    if (parameters["countries"] != null)
                    {
                        request.Country = ((List<string>)parameters["countries"]).FirstOrDefault();

                    }

                    if (parameters["places"] != null)
                    {
                        request.Place = ((List<string>)parameters["places"]).FirstOrDefault();

                    }

                    if (parameters["startDate"] != null)
                    {
                        if (request.PeriodStart.Year >= 2026 || request.PeriodStart.Year == 0001)
                        {
                            //this is another fudge, the models can only predict from when there is data, so if the current year 2026 is passed or the default year 0001, force to a particular year when we know there is data.
                            request.PeriodStart = new DateOnly(2024, 09, 08);

                            //additionally fudge the data params to get nodes for RAG:
                            parameters["periodEnd"] = new LocalDateTime(2024, 09, 08, 0, 0, 0);
                            parameters["periodStart"] = new LocalDateTime(2025, 09, 08, 0, 0, 0);


                        }
                        else
                        {
                            request.PeriodStart = new DateOnly(((LocalDateTime)parameters["startDate"]).Year, ((LocalDateTime)parameters["startDate"]).Month, ((LocalDateTime)parameters["startDate"]).Day);
                        }
                    }

                    predictions = ConflictQueryClient.QueryConflict(baseUrl: null, request);

                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine($"Predictions from model: {predictions}");
                    Console.ResetColor();
                }



                //load the nodes into human (or SLM...) readable "fact" strings:

                List<Dictionary<string, object>> nodes = new List<Dictionary<string, object>>();
                List<string> facts = new List<string>();
                if (intent != "fallback")
                {

                    if (intent == "event_centric")
                    {

                        //Event centric queries are handled differently, as they are based on semantic similarity rather than a direct query. We generate an embedding for the user prompt and then use that to find similar events in the KG.
                        double[] embedding = await EmbeddingHelper.GenerateSingleEmbedding(content: userPrompt);
                        facts = await new Neo4jQueryService(uri, username, password).LoadSimilarEvents(embedding, kgName, topN: 5, placeName: ((List<string>)parameters["places"]).FirstOrDefault(), requiredCosineSimilarity: 0.3);
                    }
                    else
                    {
                        nodes = await new Neo4jQueryService(uri, username, password).ExecuteQueryAsync(template, parameters, kgName);

                        //get nodes from the KG:
                        facts = ProcessNodesToStringFacts(nodes);

                        //filter facts for relevance
                        facts = await FilterMostRelevantFacts(facts, topN: 5, userPrompt: userPrompt);
                    }

                }

                //Output the facts to console (again for debugging)
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"Nodes: {nodes.Count}; Facts: {facts.Count}");
                foreach (string fact in facts)
                {
                    Console.WriteLine(Environment.NewLine + fact);
                }
                Console.ResetColor();

                //set the system prompt for the actual query:
                SetSystemPrompt(Constants.Constants.systemPromptGeneric);

                string promptForQuery = BuildPrompt(false, facts, predictions);

                //Make the request to the model:
                var queryPrompt = await _http.PostAsJsonAsync("/api/generate", new
                {
                    model = _modelName,
                    prompt = promptForQuery,
                    stream = false
                });

                var queryJson = await queryPrompt.Content.ReadFromJsonAsync<Dictionary<string, object>>();
                var queryReply = queryJson?["response"]?.ToString() ?? "";


                if (string.IsNullOrWhiteSpace(queryReply))
                {
                    throw new InvalidOperationException("Model's response is blank.");
                }
                else
                {
                    //output the response to console
                    Console.ForegroundColor = ConsoleColor.Cyan;
                    Console.WriteLine("ConflictChat: " + queryReply);
                    Console.ResetColor();
                    Console.WriteLine();

                    //the model does sometimes like to include rogue ChatML tags in its output, so we clean them out here.
                    reply = StringHelper.RemoveAllChatMLTags(StringHelper.CleanModelResponse(queryReply));

                    //add the reply to the short term memory. 
                    await _shortTermMemory.AddAsync("assistant", reply, this);

                }

            }


            return reply;
        }

        /// <summary>
        /// Generates predictions for KG-RAG enabled SLM predictions. 
        /// </summary>
        /// <param name="kgName"></param>
        /// <param name="uri"></param>
        /// <param name="username"></param>
        /// <param name="password"></param>
        /// <returns>string: the model's response</returns>
        /// <remarks>/GenerateSLMPredictions</remarks>
        /// <exception cref="InvalidOperationException"></exception>
        public async Task<string> AskModelForSLMPrediction(string prompt, string kgName, string uri, string username, string password, string placeName, string countryName, DateTime startDate, DateTime endDate, bool makeClassicalMLPrediction)
        {

            int tryCount = 0;
            while (tryCount < 3)
            {
                try
                {

                    const int distanceKM = 10;

                    List<string> facts = new List<string>();

                    //Load prediction from the model:
                    if (makeClassicalMLPrediction)
                    {
                        List<string> factsClassicalMLPred = new List<string>();
                        string classicalMLPrediction = ConflictQueryClient.QueryConflict(baseUrl: null, country: countryName, place: placeName, startDate: endDate); //We give the model the end date, likely 2024 as the startDate - endDate period could be quite long. 

                        string forOrWithin = (classicalMLPrediction == "Conflict") ? "within" : "for";
                        factsClassicalMLPred.Add($"•A trained machine learning model made a prediction of {classicalMLPrediction} for {placeName} in {countryName} {forOrWithin} the next 12 months. You may ignore this prediction if the evidence does not support it.");
                        facts.AddRange(factsClassicalMLPred);
                    }

                    //Load recent events
                    List<string> factsRecent = (await new ConflictCommon.Classes.StaticHelpers.Neo4jQueryService(uri, username, password).LoadFactsForSLMPrediction_RecentEvents(kgName, distanceKM, countryName, placeName, startDate, endDate));
                    if (factsRecent.Count > 0)
                    {
                        factsRecent.Insert(0, $"{Environment.NewLine}Recent events within {distanceKM} kilometers of {placeName}:");
                        facts.AddRange(factsRecent);
                    }

                    //Load high severity/fatality events
                    List<string> factsHighSeverity = (await new ConflictCommon.Classes.StaticHelpers.Neo4jQueryService(uri, username, password).LoadFactsForSLMPrediction_HighSeverityFatalitiesEvents(kgName, distanceKM, countryName, placeName, startDate, endDate));
                    if (factsHighSeverity.Count > 0)
                    {
                        factsHighSeverity.Insert(0, $"{Environment.NewLine}Recent events with high severity (a scale 0 (min) to 5 (max)) or high numbers of fatalities within {distanceKM} kilometers of {placeName}:");
                        facts.AddRange(factsHighSeverity);
                    }

                    //Load actor activity
                    List<string> factsActorActivity = (await new ConflictCommon.Classes.StaticHelpers.Neo4jQueryService(uri, username, password).LoadFactsForSLMPrediction_ActorsLastActive(kgName, distanceKM, countryName, placeName, startDate, endDate));
                    if (factsActorActivity.Count > 0)
                    {
                        factsActorActivity.Insert(0, $"{Environment.NewLine}Recent activity of groups within {distanceKM} kilometers of {placeName}:");
                        facts.AddRange(factsActorActivity);
                    }

                    if (facts.Count() == 0)
                    {
                        facts.Add($"There are no instances of past conflict events in the local region (within 10KM) since {ConflictCommon.Classes.StaticHelpers.StringHelper.FormatDateForSLM(startDate)}.");
                    }




                    if (facts.Count > 0)
                    {
                        facts = facts.Distinct().ToList(); //remove duplicates

                        //process the provided prompt to include the facts loaded:
                        prompt += $"{Environment.NewLine} Known past events to inform your response follow:";
                        prompt += Environment.NewLine;
                        prompt += string.Join(Environment.NewLine, facts);
                    }

                    //Write the prompt
                    Console.ForegroundColor = ConsoleColor.Gray;
                    Console.WriteLine(prompt);
                    Console.ResetColor();

                    //Debug.WriteLine(prompt);
                    //Make the request to the model:
                    var response = await _http.PostAsJsonAsync("/api/generate", new
                    {
                        model = _modelName,
                        prompt = prompt,
                        stream = false
                    });

                    var json = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();
                    var reply = json?["response"]?.ToString() ?? "";


                    if (string.IsNullOrWhiteSpace(reply))
                    {
                        throw new InvalidOperationException("Model's response is blank.");
                    }
                    else
                    {
                        return reply;
                    }

                }
                catch (Exception ex)
                {
                    tryCount += 1;
                }
            }
            return "Error";
        }





        /// <summary>
        /// apply processing to get the most relevant facts from the KG query results using cosine simialrity. 
        /// </summary>
        /// <param name="facts">List of string facts</param>
        /// <param name="topN">Number of top relevant facts to return</param>
        /// <param name="userPrompt">The user's prompt for relevance scoring</param>
        /// <returns></returns>
        private async Task<List<string>> FilterMostRelevantFacts(List<string> facts, int topN, string userPrompt)
        {

            try
            {


                if (facts.Count < topN)
                {
                    return facts;

                }
                else
                {
                    double[] embedding = await EmbeddingHelper.GenerateSingleEmbedding(userPrompt);
                    Dictionary<string, float> similarity = new Dictionary<string, float>();
                    for (int i = 0; i < facts.Count; i++)
                    {
                        double[] factEmbedding = await EmbeddingHelper.GenerateSingleEmbedding(facts[i]);
                        float cosineSimilarity = (float)EmbeddingHelper.CosineSimilarity(new double[][] { embedding }, new double[][] { factEmbedding });

                        if (!similarity.ContainsKey(facts[i]))
                        {
                            similarity.Add(facts[i], cosineSimilarity);
                        }

                    }
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine($"...Used cosine similarity to identify {topN} facts for RAG.");
                    Console.ResetColor();

                    return similarity.OrderByDescending(x => x.Value).Take(topN).Select(x => x.Key).ToList();

                }
            }
            catch (Exception ex)
            {
                throw new Exception("Exception thrown on FilterMostRelevantFacts(): " + ex.Message);
            }


        }

        #region "Node Processing"
        /// <summary>
        /// Converts the model's response to a string of facts for KGRAG. 
        /// </summary>
        /// <param name="nodes"></param>
        /// <returns></returns>
        private List<string> ProcessNodesToStringFacts(List<Dictionary<string, object>> nodes)
        {
            var facts = new List<(DateTime? date, string text)>();

            foreach (var node in nodes)
            {
                // Extract event nodes (may be single or list)
                var events = ExtractNodes(node, "events")
                             ?? ExtractNodes(node, "recent_events")
                             ?? ExtractNodes(node, "prior_events")
                             ?? ExtractSingleNode(node, "e")
                             ?? ExtractSingleNode(node, "target");

                // Extract actors
                var actors = ExtractNodes(node, "actors")
                             ?? ExtractNodes(node, "involved_actors")
                             ?? ExtractNodes(node, "target_actors")
                             ?? ExtractNodes(node, "prior_actors");

                // Extract places
                var places = ExtractNodes(node, "places")
                             ?? ExtractNodes(node, "place")
                             ?? ExtractSingleNode(node, "p")
                             ?? ExtractSingleNode(node, "country");


                if (events == null || events.Count == 0)
                {
                    //Console.ForegroundColor = ConsoleColor.Yellow;
                    //Console.WriteLine("No events from query.");
                    //Console.ResetColor();
                    continue;
                }


                foreach (var ev in events)
                {
                    var props = ev["properties"] as Dictionary<string, object>;
                    if (props == null) continue;

                    // Event fields
                    string summary = props.TryGetValue("summary", out var s) ? s?.ToString() : null;
                    string subtype = props.TryGetValue("subtype", out var st) ? st?.ToString() : null;
                    string type = props.TryGetValue("type", out var t) ? t?.ToString() : null;
                    string disorderType = props.TryGetValue("disorderType", out var dt) ? dt?.ToString() : null;
                    int fatalities = props.TryGetValue("fatalities", out var f) ? Convert.ToInt32(f) : 0;
                    int severity = props.TryGetValue("severity", out var sev) ? Convert.ToInt32(sev) : 0;

                    DateTime? date = null;
                    if (props.TryGetValue("datetime", out var d))
                    {
                        if (DateTime.TryParse(d.ToString(), out var parsed))
                            date = parsed;
                    }

                    // Actor descriptions
                    string actorText = "";
                    if (actors != null)
                    {
                        var actorStrings = actors.Select(a =>
                        {
                            var ap = a["properties"] as Dictionary<string, object>;
                            string name = ap?["name"]?.ToString();
                            string typeA = ap?["type"]?.ToString();
                            return $"{name} ({typeA})";
                        }).ToList();

                        actorText = actorStrings.Count > 0
                            ? $"Actors involved: {string.Join(", ", actorStrings)}. "
                            : "";
                    }

                    // Place descriptions
                    string placeText = "";
                    if (places != null)
                    {
                        var placeStrings = places.Select(p =>
                        {
                            var pp = p["properties"] as Dictionary<string, object>;
                            return pp?["name"]?.ToString();
                        }).Where(x => x != null).ToList();

                        placeText = placeStrings.Count > 0
                            ? $"Location: {string.Join(", ", placeStrings)}. "
                            : "";
                    }

                    // Build fact text
                    var sb = new StringBuilder();

                    if (date != null)
                        sb.Append($"On {date:yyyy-MM-dd}, ");

                    if (!string.IsNullOrEmpty(subtype))
                        sb.Append($"{subtype} event occurred. ");
                    else if (!string.IsNullOrEmpty(type))
                        sb.Append($"{type} event occurred. ");
                    else if (!string.IsNullOrEmpty(disorderType))
                        sb.Append($"{disorderType} event occurred. ");

                    if (!string.IsNullOrEmpty(summary))
                        sb.Append($"Summary: {summary}. ");

                    if (fatalities > 0)
                        sb.Append($"Fatalities: {fatalities}. ");

                    sb.Append($"Severity: {severity}. ");

                    sb.Append(actorText);
                    sb.Append(placeText);

                    facts.Add((date, sb.ToString().Trim()));
                }
            }

            // Sort by date
            return facts
                .OrderBy(f => f.date ?? DateTime.MaxValue)
                .Select(f => f.text)
                .ToList();
        }

        private List<Dictionary<string, object>> ExtractNodes(Dictionary<string, object> row, string key)
        {
            if (!row.ContainsKey(key)) return null;

            if (row[key] is List<object> list)
                return list.Cast<Dictionary<string, object>>().ToList();

            if (row[key] is List<Dictionary<string, object>> dictList)
                return dictList;

            return null;
        }

        private List<Dictionary<string, object>> ExtractSingleNode(Dictionary<string, object> row, string key)
        {
            if (!row.ContainsKey(key)) return null;

            if (row[key] is Dictionary<string, object> node)
                return new List<Dictionary<string, object>> { node };

            return null;
        }

        ///// <summary>
        ///// Obsolete method for deriving string facts based on a prompt. Present for reference only. 
        ///// </summary>
        ///// <param name="userPrompt"></param>
        ///// <returns></returns>
        //[Obsolete("ProduceFactsToInformResponseAsync() is deprecated and must not be used.", true)]
        //private async Task<List<string>> ProduceFactsToInformResponseAsync(string userPrompt)
        //{
        //    List<(DateTime Start, DateTime End)> dateRanges = NLPTimeExtractor.ExtractDateRanges(userPrompt);

        //    Dictionary<string, (string Type, string NodeID)> namedEntities = NERHelper.IdentifyNamedEntities(userPrompt, kgName: "sudan");

        //    Neo4jQueryService service = new Neo4jQueryService(
        //          AppSettingsHelper.LoadAppSetting("Neo4JInstanceSettings:KG_uri"),
        //            AppSettingsHelper.LoadAppSetting("Neo4JInstanceSettings:KG_username"),
        //                AppSettingsHelper.LoadAppSetting("Neo4JInstanceSettings:KG_password")
        //        );

        //    //Extract places within the named places:
        //    List<int> placeNodeIds = new List<int>();
        //    List<INode> placeNodes = new List<INode>();
        //    if (namedEntities.Any(x => x.Value.Type == "Place"))
        //    {
        //        placeNodeIds = namedEntities.Where(x => x.Value.Type == "Place").Select(x => int.Parse(x.Value.NodeID)).ToList();
        //        placeNodes = await service.ExecutePlacesWithinPlacesQueryAsync(placeNodeIds: placeNodeIds, kgName: "sudan");

        //    }

        //    //Extract all events involving the named actor (only expected to be one node per named actor)
        //    //if any place nodes are loaded, then we'll filter to only those places. 
        //    List<int> actorNodeIds = new List<int>();
        //    if (namedEntities.Any(x => x.Value.Type == "Actor"))
        //    {

        //        actorNodeIds = namedEntities.Where(x => x.Value.Type == "Actor").Select(x => int.Parse(x.Value.NodeID)).ToList();
        //    }
        //    List<long> placeNodesWithinNodes = placeNodes.Select(x => x.Id).ToList();
        //    List<(INode e, INode place, INode actor)> results = await service.ExecuteEventsInvolvingActorQueryAsync(actorNodeIds: actorNodeIds, placeNodeIds: placeNodesWithinNodes, kgName: "sudan", dateRanges: dateRanges);

        //    List<string> facts = new List<string>();
        //    if (results != null)
        //    {

        //        //Process actor nodes:
        //        List<INode> actorNodes = results.Select(r => r.actor).Distinct().ToList();
        //        foreach (INode actorNode in actorNodes)
        //        {
        //            string fact = $"{actorNode.Properties["name"]} is a {actorNode.Properties["type"]}.";
        //            facts.Add(fact);

        //            Console.ForegroundColor = ConsoleColor.Yellow;
        //            Console.WriteLine($"{fact}; Actor node Id: {actorNode.Id}");
        //            Console.ResetColor();
        //        }

        //        //Process event/place/actor node triples:
        //        foreach (var result in results)
        //        {
        //            List<INode> otherActors = new List<INode>();
        //            string otherActorsString = "";
        //            if (results.Any(x => x.e.ElementId == result.e.ElementId && x.actor.Id != result.actor.Id))
        //            {
        //                otherActors = results.Where(x => x.e.ElementId == result.e.ElementId && x.actor.Id != result.actor.Id).Select(x => x.actor).ToList();
        //                otherActorsString = string.Join(", ", otherActors.Select(x => x.Properties["name"].ToString()));
        //            }

        //            string fact = $"On {result.e.Properties["datetime"].ToString()} {result.actor.Properties["name"]} were involved in {result.e.Properties["subtype"]} in {result.place.Properties["name"]} (Source: {result.e.Properties["source"]})";


        //            if (otherActors.Count() > 0)
        //            {
        //                fact += $" Other involved groups were {otherActorsString}.";
        //            }

        //            if ((long)result.e.Properties["fatalities"] > 0)
        //            {
        //                fact += $" There were {result.e.Properties["fatalities"]} fatalities.";
        //            }



        //            facts.Add(fact);

        //            Console.ForegroundColor = ConsoleColor.Yellow;
        //            Console.WriteLine($"{fact}; Event node Id: {result.e.Id}");
        //            Console.ResetColor();
        //        }

        //    }


        //    await service.DisposeAsync();

        //    return facts;

        //}

        #endregion

        public async Task<string> AskModelRaw(string userPrompt, bool addToMemory = true)
        {
            if (addToMemory) //do not add if in command mode. 
            {
                await _shortTermMemory.AddAsync("user", userPrompt, this);
            }

            // List<string> factsFromKG = ProduceFactsToInformResponseAsync(userPrompt).Result;
            List<string> factsFromKG = null;
            string prompt = "";
            if (addToMemory)
            {
                prompt = BuildPrompt(false, factsFromKG);
            }
            else
            {
                prompt = userPrompt;
            }

            //Make the request to the model:
            var response = await _http.PostAsJsonAsync("/api/generate", new
            {
                model = _modelName,
                prompt,
                stream = false
            });

            var json = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();
            var reply = json?["response"]?.ToString() ?? "";


            if (string.IsNullOrWhiteSpace(reply))
            {
                throw new InvalidOperationException("Model's response is blank.");
            }

            else
            {
                //Do nothing
                //TODO: Play a sound here. 
            }


            return reply;
        }




    }
}
