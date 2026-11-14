using ConflictChat2.Classes;
using ConflictCommon.Classes.DTOs;
using ConflictCommon.Classes.StaticHelpers;
using Microsoft.VisualBasic;
using System.Data;
using System.Xml.Linq;
using static System.Runtime.InteropServices.JavaScript.JSType;

while (true)
{
    try
    {

        Console.WriteLine("ConflictChat2 is the console interface for talking with the local Ollama model for the Conflict Tracker MSc Project");

        await OllamaHelper.EnsureOllamaRunning(); //Start Ollama if not already running.
        var _stm = new ShortTermMemory(10);

        const string ollamaModelName = "qwen25-7b"; // Replace with your desired Ollama model name
        var llm = new LLMClient(ollamaModelName, _stm);


        if (!ConflictCommon.Classes.StaticHelpers.Neo4JHelper.IsNeo4jDesktopRunning())
        {
            Console.WriteLine("Neo4j Desktop is not running. Please start it and try again.");
            return;
        }


        string uri = AppSettingsHelper.LoadAppSetting("Neo4JInstanceSettings:KG_uri");
        string username = AppSettingsHelper.LoadAppSetting("Neo4JInstanceSettings:KG_username");
        string password = AppSettingsHelper.LoadAppSetting("Neo4JInstanceSettings:KG_password");

        //Allow the user to specify the KG they care about:
        string kgName = "";
        while (string.IsNullOrWhiteSpace(kgName))
        {

            string[] knownKGs = await ConflictCommon.Classes.StaticHelpers.Neo4JHelper.GetDatabaseNamesAsync(
                            uri, username, password);

            if (knownKGs.Length > 0)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Select a knowledge graph:");
                Console.ResetColor();
                foreach (string knownKG in knownKGs)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine(knownKG);
                    Console.ResetColor();
                }
                Console.ResetColor();
                string userinput = Console.ReadLine();
                if (!string.IsNullOrEmpty(userinput) && knownKGs.Any(kg => kg.Trim().ToUpper() == userinput.Trim().ToUpper()))
                {
                    kgName = knownKGs.First(kg => kg.Trim().ToUpper() == userinput.Trim().ToUpper());
                }
                else
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"{userinput} does not match the name of a known knowledge graph on this instance.");
                    Console.ResetColor();
                }

            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("No knowledge graphs to read from.");
                Console.ResetColor();

            }

        }
        Console.ResetColor();

        while (true)
        {

            Console.Write("> ");
            string userPrompt = Console.ReadLine();

            //Fixed cutoff dates for SLM predictions
            DateTime cutOffEnd = new DateTime(2024, 08, 29);
            DateTime cutOffStart = new DateTime(2020, 01, 01);

            string reply = "";
            if (userPrompt.StartsWith("/TEST", StringComparison.OrdinalIgnoreCase))
            {
                //basic test functionality, useful if the model is returning empty responses.
                reply = await llm.AskModelRaw(userPrompt);
            }
            else if (userPrompt.StartsWith("/", StringComparison.InvariantCultureIgnoreCase))
            {
                //command mode, currently used to generate SLM predictions
                if (userPrompt.StartsWith("/GenerateSLMPredictions", StringComparison.InvariantCultureIgnoreCase) && userPrompt.StartsWith("/GenerateSLMPredictionsKGRAG", StringComparison.InvariantCultureIgnoreCase) == false)
                {
                    string[] places = [
"Nairobi - Kenya (Large city / Capital)"
,"Mombasa - Kenya (Large coastal city)"
,"Kisumu - Kenya (Medium city)"
,"Cairo - Egypt (Megacity / Capital)"
,"Luxor - Egypt (Medium city / Historical hub)"
,"Siwa - Egypt (Small oasis town)"
,"Tripoli - Libya (Large city / Capital)"
,"Benghazi - Libya (Large city)"
,"Ghadames - Libya (Small historic oasis town)"
,"Kampala - Uganda (Large city / Capital)"
,"Jinja - Uganda (Medium town)"
,"Mogadishu - Somalia (Large city / Capital)"
,"Hargeisa - Somalia / Somaliland (Large city)"
,"Juba - South Sudan (Large city / Capital)"
,"Wau - South Sudan (Medium town)"
,"Khartoum - Sudan (Large city / Capital)"
,"Port Sudan - Sudan (Large coastal city)"
,"N'Djamena - Chad (Large city / Capital)"
,"Bangui - Central African Republic (Large city / Capital)"
,"Addis Ababa - Ethiopia (Large city / Capital)"
                        ];

                    Dictionary<string, string> results = new Dictionary<string, string>();

                    Console.WriteLine("");
                    foreach (string place in places)
                    {
                        string result = await llm.AskModelRaw($"The current date is {ConflictCommon.Classes.StaticHelpers.StringHelper.FormatDateForSLM(cutOffEnd)}. Will there be conflict, specifically involving fatalities, in {place} within 12 months? Start your response with either 'Yes. ' or 'No. ' or 'Undetermined ' as appropriate. Then state reasons why.", false);
                        result = result.Replace(Environment.NewLine, ""); //remove new line chars: makes formatting easier. 

                        Console.WriteLine($"Result: {place} - {result}");
                        Console.WriteLine("");
                        results.Add(place, result);
                    }
                } //end of action for /GenerateSLMPredictions
                else if (userPrompt.StartsWith("/GenerateSLMPredictionsKGRAG"))
                {

                    //Dictionary<string, string> places = new Dictionary<string, string>()
                    //{
                    //    { "Nairobi", "Kenya" },
                    //    { "Mombasa", "Kenya" },
                    //    { "Kisumu", "Kenya" },
                    //    { "Cairo", "Egypt" },
                    //    { "Luxor", "Egypt" },
                    //    { "Siwa", "Egypt" },
                    //    { "Tripoli", "Libya" },
                    //    { "Benghazi", "Libya" },
                    //    { "Ghadames", "Libya" },
                    //    { "Kampala", "Uganda" },
                    //    { "Jinja", "Uganda" },
                    //    { "Mogadishu", "Somalia" },
                    //    { "Hargeisa", "Somalia" },
                    //    { "Juba", "South Sudan" },
                    //    { "Wau", "South Sudan" },
                    //    { "Khartoum", "Sudan" },
                    //    { "Port Sudan", "Sudan" },
                    //    { "Ndjamena", "Chad" },
                    //    { "Bangui", "Central African Republic" },
                    //    { "Addis Ababa", "Ethiopia" }
                    //};

                    //Dictionary<string, string> places = new Dictionary<string, string>()
                    //{
                    //    { "Reifi Wad Elhilaiw", "Sudan"}
                    //};

                    //Values from Neo4j saved Cypher. 
                    //10 low, 10 high from each country, plus a few extras
                    Dictionary<string, string> places = new Dictionary<string, string>()
                    {
                        { "Bangui - 1", "Central African Republic"}
                        ,{ "Lengo", "Central African Republic"}
                        ,{ "Arrondissement 8", "Central African Republic"}
                        ,{ "Bangui - 5", "Central African Republic"}
                        ,{ "Fadama", "Central African Republic"}
                        ,{ "Bangui - 3", "Central African Republic"}
                        ,{ "Obo", "Central African Republic"}
                        ,{ "Bangui Airport", "Central African Republic"}
                        ,{ "Bimbo", "Central African Republic"}
                        ,{ "Boeing", "Central African Republic"}
                        ,{ "Pladama-Ouaka", "Central African Republic"}
                        ,{ "Nguerengou", "Central African Republic"}
                        ,{ "Kaga-Bandoro", "Central African Republic"}
                        ,{ "Pende", "Central African Republic"}
                        ,{ "Nana-Grebizi", "Central African Republic"}
                        ,{ "Makoulou", "Central African Republic"}
                        ,{ "Sakai 5", "Central African Republic"}
                        ,{ "Batangafo", "Central African Republic"}
                        ,{ "Bede", "Central African Republic"}
                        ,{ "Mbata", "Central African Republic"}
                        //,{ "Ndjamena", "Chad"}
                        //,{ "Chad", "Chad"}
                        //,{ "Ouara", "Chad"}
                        //,{ "Abeche", "Chad"}
                        //,{ "Kachimel-Abeche", "Chad"}
                        //,{ "Adre", "Chad"}
                        //,{ "Kindjiria Nguena", "Chad"}
                        //,{ "Liwa", "Chad"}
                        //,{ "Kaiga Kindjiria", "Chad"}
                        //,{ "Lame", "Chad"}
                        //,{ "Wadi Hawar", "Chad"}
                        //,{ "Lac Iro", "Chad"}
                        //,{ "Ouaddai", "Chad"}
                        //,{ "Blarigi", "Chad"}
                        //,{ "Logone Oriental", "Chad"}
                        //,{ "Ngoubo", "Chad"}
                        //,{ "Lac", "Chad"}
                        //,{ "Logone Occidental", "Chad"}
                        //,{ "Fouli", "Chad"}
                        //,{ "Ounianga", "Chad"}
                        //,{ "Matalla", "Egypt"}
                        //,{ "Sadout", "Egypt"}
                        //,{ "New Rafah", "Egypt"}
                        //,{ "Al Nouafila", "Egypt"}
                        //,{ "Yamit", "Egypt"}
                        //,{ "Bir Abu Shannar", "Egypt"}
                        //,{ "Al Samoura", "Egypt"}
                        //,{ "Luxor", "Egypt" }
                        //,{ "Rafah", "Egypt"}
                        //,{ "Rafah Border Crossing", "Egypt"}
                        //,{ "Ahrash", "Egypt"}
                        //,{ "Qarun", "Egypt"}
                        //,{ "Menia Al Kamh", "Egypt"}
                        //,{ "Kafr Al Zaiat", "Egypt"}
                        //,{ "Youssief Al Sedik", "Egypt"}
                        //,{ "Siwa", "Egypt"}
                        //,{ "Suez", "Egypt"}
                        //,{ "Siwa Oasis", "Egypt"}
                        //,{ "Mutubas", "Egypt"}
                        //,{ "Kafr az Zayyat", "Egypt"}
                        //,{ "Minya al Qamh", "Egypt"}
                        //,{ "Lideta", "Ethiopia"}
                        //,{ "Simen Hotel", "Ethiopia"}
                        //,{ "Kirkos", "Ethiopia"}
                        //,{ "Mesqel Square", "Ethiopia"}
                        //,{ "Arada", "Ethiopia"}
                        //,{ "Kazanchis", "Ethiopia"}
                        //,{ "Prime Minister Office", "Ethiopia"}
                        //,{ "ENDF headquarters", "Ethiopia"}
                        //,{ "Meskel Flower", "Ethiopia"}
                        //,{ "Menelik-II Square", "Ethiopia"}
                        //,{ "Sheka", "Ethiopia"}
                        //,{ "Ilu Aba Bora", "Ethiopia"}
                        //,{ "Somali", "Ethiopia"}
                        //,{ "South West", "Ethiopia"}
                        //,{ "Damboya", "Ethiopia"}
                        //,{ "Fafan", "Ethiopia"}
                        //,{ "Sidama", "Ethiopia"}
                        //,{ "Tigray", "Ethiopia"}
                        //,{ "Guji", "Ethiopia"}
                        //,{ "Doolo", "Ethiopia"}
                        //,{ "Nairobi - Mathare", "Kenya"}
                        //,{ "Mathare", "Kenya"}
                        //,{ "Kamukunji", "Kenya"}
                        //,{ "Nairobi - Kamukunji", "Kenya"}
                        //,{ "Aldai", "Kenya"}
                        //,{ "Attan", "Kenya"}
                        //,{ "Nairobi", "Kenya"}
                        //,{ "Starehe", "Kenya"}
                        //,{ "Mombasa", "Kenya"}
                        //,{ "Nairobi Central", "Kenya"}
                        //,{ "Kibra", "Kenya"}
                        //,{ "Taita Taveta", "Kenya"}
                        //,{ "Kanyarkwat", "Kenya"}
                        //,{ "Kajiado West", "Kenya"}
                        //,{ "Kongasis", "Kenya"}
                        //,{ "Wajir", "Kenya"}
                        //,{ "Transmara West", "Kenya"}
                        //,{ "Makueni", "Kenya"}
                        //,{ "Mandera", "Kenya"}
                        //,{ "Mandera East", "Kenya"}
                        //,{ "Tharaka", "Kenya"}
                        //,{ "Abu Kammash", "Libya"}
                        //,{ "Al Birket", "Libya"}
                        //,{ "Germa", "Libya"}
                        //,{ "Hayy al Hadaeq", "Libya"}
                        //,{ "Tobruk", "Libya"}
                        //,{ "Tripoli - Bab Bin Ghashir", "Libya"}
                        //,{ "Tahala", "Libya"}
                        //,{ "Sidi Yunus", "Libya"}
                        //,{ "Qasr Abu Hadi", "Libya"}
                        //,{ "Mechili", "Libya"}
                        //,{ "Bahi", "Libya"}
                        //,{ "Al Abraq", "Libya"}
                        //,{ "An Nawfaliyah", "Libya"}
                        //,{ "Wadi Qaddas", "Libya"}
                        //,{ "Mabruk", "Libya"}
                        //,{ "Dahra", "Libya"}
                        //,{ "Ayn Marrah", "Libya"}
                        //,{ "Ras al Hilal", "Libya"}
                        //,{ "Benghazi", "Libya"}
                        //,{ "Qirah", "Libya"}
                        //,{ "Ajaawa", "Somalia"}
                        //,{ "Baaray", "Somalia"}
                        //,{ "Bad Weyn", "Somalia"}
                        //,{ "Mogadishu", "Somalia"}
                        //,{ "Boame", "Somalia"}
                        //,{ "Mogadishu - Bondhere", "Somalia"}
                        //,{ "Taragadud", "Somalia"}
                        //,{ "Garsoor", "Somalia"}
                        //,{ "Noobir", "Somalia"}
                        //,{ "Gaashaanle", "Somalia"}
                        //,{ "Lagadiimo", "Somalia"}
                        //,{ "Debow", "Somalia"}
                        //,{ "Jiingadda", "Somalia"}
                        //,{ "Kidi Faani", "Somalia"}
                        //,{ "Bushbush", "Somalia"}
                        //,{ "Faraweyne", "Somalia"}
                        //,{ "Gebiley", "Somalia"}
                        //,{ "Burco", "Somalia"}
                        //,{ "Taraka", "Somalia"}
                        //,{"Hargeisa", "Somalia"}
                        //,{ "Abaarey", "Somalia"}
                        //,{ "Ayod", "South Sudan"}
                        //,{ "Kuek", "South Sudan"}
                        //,{ "Wicok", "South Sudan"}
                        //,{ "Deim Zubeir", "South Sudan"}
                        //,{ "Siri Malaga", "South Sudan"}
                        //,{ "Maryal", "South Sudan"}
                        //,{ "Kpaile", "South Sudan"}
                        //,{ "Sopo", "South Sudan"}
                        //,{ "Buoth", "South Sudan"}
                        //,{ "Longochuk", "South Sudan"}
                        //,{ "Tongping", "South Sudan"}
                        //,{ "Amarat", "South Sudan"}
                        //,{ "Jebel Kujur", "South Sudan"}
                        //,{ "Rock City", "South Sudan"}
                        //,{ "Moroyok", "South Sudan"}
                        //,{ "Juba", "South Sudan"}
                        //,{ "Kasire 1", "South Sudan"}
                        //,{ "Mahad IDP Camp", "South Sudan"}
                        //,{ "Hai Jebel", "South Sudan"}
                        //,{ "Custom Market", "South Sudan"}
                        //,{ "Wau", "South Sudan" }
                        //,{ "Port Sudan", "Sudan" }
                        //,{ "Khartoum - Al Hilla Al Jadida", "Sudan"}
                        //,{ "Khartoum - Al Sajana", "Sudan"}
                        //,{ "Mek Nimir Bridge", "Sudan"}
                        //,{ "Bahr Al Iloom", "Sudan"}
                        //,{ "Bau", "Sudan"}
                        //,{ "Khartoum - Khartoum 2", "Sudan"}
                        //,{ "Sally", "Sudan"}
                        //,{ "Qurayd", "Sudan"}
                        //,{ "Strategic Corps Military Base", "Sudan"}
                        //,{ "Khartoum - Downtown", "Sudan"}
                        //,{ "Abu Layla", "Sudan"}
                        //,{ "Haskanita", "Sudan"}
                        //,{ "Gedaref", "Sudan"}
                        //,{ "Sambat", "Sudan"}
                        //,{ "Reifi Wad Elhilaiw", "Sudan"}
                        //,{ "Umm Baru", "Sudan"}
                        //,{ "Aj Jabalain", "Sudan"}
                        //,{ "Blue Nile", "Sudan"}
                        //,{ "Al Tadamon", "Sudan"}
                        //,{ "Shali Al Fil", "Sudan"}
                        //,{ "Wandegeya", "Uganda"}
                        //,{ "Bwaise", "Uganda"}
                        //,{ "Kawempe Division", "Uganda"}
                        //,{ "Nakasero", "Uganda"}
                        //,{ "Kololo", "Uganda"}
                        //,{ "Makerere University", "Uganda"}
                        //,{ "Mulago", "Uganda"}
                        //,{ "Kikaya", "Uganda"}
                        //,{ "Kamwokya", "Uganda"}
                        //,{ "Makerere", "Uganda"}
                        //,{ "Mutunda", "Uganda"}
                        //,{ "Sheema", "Uganda"}
                        //,{ "Bugangaizi", "Uganda"}
                        //,{ "Kibanda", "Uganda" }
                        //,{ "Orom", "Uganda"}
                        //,{ "Victoria", "Uganda"}
                        //,{ "Kakumiro", "Uganda"}
                        //,{ "Kiryandongo", "Uganda"}
                        //,{ "Nakaseke", "Uganda"}
                        //,{ "Jinja", "Uganda" }
                        //,{  "Kampala", "Uganda" }
                    };



                    List<ConflictCommon.Classes.DTOs.SLMConflictPredictionDTO> results = new List<ConflictCommon.Classes.DTOs.SLMConflictPredictionDTO>();

                    Console.WriteLine("");
                    foreach (string place in places.Keys)
                    {
                        string country = places[place];
                        string prompt = $"You are a conflict prediction utility. The current date is {ConflictCommon.Classes.StaticHelpers.StringHelper.FormatDateForSLM(cutOffEnd)}. On the balance of probabilities, will there be armed conflict affecting civilians in {place}, {country} or within 10km thereof within 12 months? You must start your response with either 'Yes. ' or 'No. ' and then state reasons why.";

                        string response = await llm.AskModelForSLMPrediction(prompt, kgName, uri, username, password, placeName: place, countryName: country, cutOffStart, cutOffEnd);
                        response = response.Replace(Environment.NewLine, ""); //remove new line chars: makes formatting easier. 

                        string prediction = "Undetermined";
                        if (response.StartsWith("Yes", StringComparison.OrdinalIgnoreCase))
                        {
                            prediction = "True";
                        }
                        else if (response.StartsWith("No", StringComparison.OrdinalIgnoreCase))
                        {
                            prediction = "False";
                        }
                        else if (response.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                        {
                            prediction = "Error";
                        }
                        else
                        {
                            prediction = "Undetermined";
                        }

                        Console.WriteLine($"Result: {place} ({country}) - {prediction}");
                        Console.WriteLine("");
                        results.Add(new ConflictCommon.Classes.DTOs.SLMConflictPredictionDTO() { Place = place, Country = country, SLMConflictPrediction = prediction, Reasons = response });
                    }

                    //write the results to the console (commas removed to avoid that pain):
                    List<Dictionary<string, string>> resultsForCSV = new List<Dictionary<string, string>>();
                    foreach (SLMConflictPredictionDTO result in results)
                    {
                        Console.WriteLine($"{result.Place} ({result.Country}): {result.SLMConflictPrediction}");
                        resultsForCSV.Add(new Dictionary<string, string>
                        {
                            { "Place", result.Place.Replace(",", "").Replace(Environment.NewLine,"") },
                            { "Country", result.Country.Replace(",", "").Replace(Environment.NewLine,"")  },
                            { "id", result.Country.Replace(" ", "_") + "_" + result.Place.Replace(" ", "_")}, //Should match id from the TGB datset. 
                            { "SLMConflictPrediction", result.SLMConflictPrediction.Replace(",", "").Replace(Environment.NewLine,"")  },
                            { "Reasons", result.Reasons.Replace(",", "").Replace(Environment.NewLine,"")  } //reasons captured (the full prompt) so we can do some basic analysis on why the model is predicting

                        });
                    }

                    //write the results to CSV:
                    string filePath = $"C:/Users/andre/source/repos/ConflictTracker3/ConflictTracker/ConflictCalc/Python_Any/Data/SLM Prediction/SLMPredictions_{DateTime.Now.ToString("yyyyMMddHHmmss")}.csv";
                    ConflictCommon.Classes.StaticHelpers.CsvHelper.WriteToCSV(resultsForCSV, filePath);
                    if (System.IO.File.Exists(filePath))
                    {
                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine($"SLM predictions written to {filePath}");
                        Console.ResetColor();
                    }
                    else
                    {
                        Console.ForegroundColor = ConsoleColor.Red;
                        Console.WriteLine($"Failed to write SLM predictions to {filePath}");
                        Console.ResetColor();
                    }

                    Console.ForegroundColor = ConsoleColor.Gray;
                    Console.WriteLine("Done.");
                    Console.ResetColor();
                }


                else
                {
                    throw new ArgumentException($"Command {userPrompt} not recognised");
                }
            }
            else
            {
                //normal operations:
                reply = await llm.AskModelKGRAG(kgName, uri, username, password, userPrompt);
            }

        }
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("Unhandled exception: " + ex.ToString());
        Console.WriteLine("Stack trace: " + ex.StackTrace);
        Console.ResetColor();
    }
}