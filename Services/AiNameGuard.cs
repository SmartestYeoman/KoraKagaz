using System.Text.RegularExpressions;

namespace KoraKagaz;

/// <summary>
/// Finds personal names that carry no label ("Ramesh Gupta attended"). Used only for text going to an AI, where hiding a word
/// too many is harmless; permanent redaction keeps its stricter rules. It knows common Indian names, titles, family
/// relations, firm endings, and two or more capitalised words in a sentence that are not ordinary words. A rare single name,
/// or a rare name alone on a line, is not found, which is why the preview and the user's own word list stay important.
/// </summary>
internal static partial class AiNameGuard
{
    private static HashSet<string> Words(string s) => new(s.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    // Names that are also everyday English words are left out on purpose.
    private static readonly HashSet<string> Known = Words("""
        Agarwal Aggarwal Agrawal Ahluwalia Ahmad Ahmed Ahuja Aiyar Ali Alva Ambani Anand Anandan Ansari Apte Arora Arya Asthana Awasthi Ayyar Azad
        Babu Bachchan Badal Bagchi Bahl Bajaj Bajpai Bakshi Balakrishnan Balan Balasubramanian Banerjee Banerji Bansal Barua Basu Batra Bedi Behera Bhagat Bhakta Bhandari Bharadwaj Bhardwaj Bhargava Bhasin Bhat Bhatia Bhatnagar Bhatt Bhattacharya Bhattacharyya Bhosale Bhushan Birla Bisht Biswas Bora Borah Borkar Bose Brar Buch
        Chahal Chakrabarti Chakraborty Chandel Chander Chandran Chandrasekaran Chandrasekhar Chatterjee Chattopadhyay Chaturvedi Chaudhari Chaudhary Chaudhry Chaudhuri Chauhan Chavan Chawla Cherian Chhabra Chokshi Chopra Choudhary Choudhury Chowdhury
        Dabas Dalal Dalmia Damle Dasgupta Dave Dayal Deo Deol Desai Deshmukh Deshpande Devan Devi Dewan Dhaliwal Dhar Dhawan Dhillon Dhingra Dixit Doshi Dua Dubey Duggal Dutta Dwivedi
        Faruqui Fernandes Fernandez Gaba Gadgil Gaikwad Gandhi Ganesan Ganesh Ganguly Garg Gavaskar George Ghosh Gill Gokhale Goel Gopal Gopalakrishnan Gopinath Goswami Govindan Gowda Goyal Grewal Grover Guha Gujral Gulati Gupta
        Haldar Handa Hegde Hussain Hussein Issac Iyengar Iyer Jadeja Jadhav Jaggi Jain Jaiswal Jayaraman Jha Jindal Joshi Juneja
        Kadam Kakkar Kalra Kamath Kamble Kamdar Kannan Kansal Kapadia Kapoor Kapur Karnik Kashyap Kasturi Katiyar Kaul Kaur Khandelwal Khanna Khare Khatri Khosla Khurana Kohli Kothari Krishna Krishnamurthy Krishnan Krishnaswamy Kulkarni Kumar Kumari Kundu Kurian Kuruvilla
        Lakshmanan Lakhani Lamba Luthra Madan Mahajan Mahapatra Maheshwari Mahto Majumdar Malhotra Malik Mallick Mandal Mangal Manohar Mathew Mathews Mathur Mehra Mehrotra Mehta Memon Menon Merchant Minhas Mishra Misra Mistry Mitra Mittal Mody Modi Mohan Mohanty Mukherjee Mukhopadhyay Murthy Murugan Muthu
        Nadar Nagarajan Naidu Naik Nair Namboodiri Nambiar Nanda Narang Narayan Narayanan Narula Natarajan Nath Nayak Nayar Nehru Nigam Oberoi Ojha
        Pandey Pandit Pandya Panicker Panigrahi Pant Parekh Parikh Parmar Patel Pathak Patil Patnaik Patra Pawar Phadke Pillai Pradhan Prajapati Prakash Prasad Puri Purohit
        Qureshi Raghavan Raghunathan Raina Rajagopal Rajagopalan Rajan Rajput Raju Ramachandran Ramakrishnan Raman Ramanathan Ramaswamy Ranganathan Rao Rastogi Rathi Rathod Rathore Raut Rawal Rawat Reddy Rengarajan Roy
        Sabharwal Sachdev Sachdeva Sahni Sahoo Sahu Saini Saluja Salvi Samanta Sampath Sandhu Sangha Sankar Sankaran Sarkar Sastry Sathe Savant Sawant Saxena Sehgal Sengupta Seshadri Sethi Sethuraman Shah Shaikh Shankar Sharma Shastri Sheikh Shenoy Shetty Shinde Shroff Shukla Siddiqui Sidhu Singh Singhal Singhania Sinha Sodhi Solanki Somani Soni Sood Srinivasan Srivastav Srivastava Subramaniam Subramanian Subramanyam Sundaram Suri Swaminathan Swamy
        Talwar Tandon Taneja Tendulkar Thakkar Thakur Thapar Thomas Tiwari Tripathi Trivedi Tyagi Upadhyay Vaidya Varghese Varma Varshney Vasudevan Venkataraman Venkatesan Venkatesh Verma Vohra Vyas Wadhwa Walia Yadav Zaveri
        Aarav Abhay Abhijeet Abhijit Abhinav Abhishek Aditi Aditya Ajay Ajit Akash Akhil Akshat Akshay Alok Amar Amarjeet Amit Amita Amitabh Amrita Anil Anita Anjali Anjana Ankit Ankita Ankur Anup Anupama Anuradha Anurag Aparna Archana Arjun Arti Arun Aruna Arvind Asha Ashish Ashok Ashwin Atul Avinash
        Bhavna Bhavesh Bhupendra Brijesh Chandan Chandrakant Chetan Chirag Darshan Deepa Deepak Deepika Devendra Dhananjay Dharmendra Dhruv Dilip Dinesh Dipak Divya Farhan Gaurav Gautam Geeta Girish Gita Govind Gurpreet Harish Harpreet Harsh Harsha Harshad Hemant Hetal Himanshu Hitesh
        Imran Indira Irfan Jagdish Jatin Jaya Jayant Jayanti Jayesh Jignesh Jitendra Jyoti Kailash Kalpana Kamal Kamala Kamlesh Kanchan Karan Kartik Kavita Ketan Kiran Kishore Komal Kunal Lakshmi Lalit Lata Laxmi Leela Madhav Madhu Madhuri Mahendra Mahesh Manish Manisha Manju Manjunath Manoj Mayank Mayur Meena Meenakshi Meera Megha Milind Mohammad Mohammed Mohini Mohit Mukesh Mukul
        Nandini Narendra Naresh Naveen Navin Neelam Neeraj Neeta Neha Nikhil Nilesh Nilima Niraj Nisha Nitesh Nitin Omkar Omprakash Padma Pallavi Pankaj Paresh Parul Pavan Pawan Pooja Prabhakar Pradeep Prafulla Pramod Pranav Prasanna Prashant Pratap Pratibha Praveen Pravin Preeti Prem Preetam Priti Priya Priyanka Purnima Pushpa
        Radha Radhika Raghav Rahul Raj Rajat Rajeev Rajendra Rajesh Rajeshwari Rajiv Rajkumar Rajni Rakesh Ramesh Ranjan Ranjit Rashmi Ravi Ravindra Rekha Renu Renuka Reshma Ritesh Ritu Rohan Rohini Rohit Ruchi Rupa Rupesh Sachin Sameer Samir Sandeep Sangeeta Sanjana Sanjay Sanjeev Santosh Sarita Sarla Satish Satyendra Savita Seema Shabana Shailesh Shalini Shanti Sharad Shashi Sheela Shilpa Shivani Shobha Shreya Shubham Shweta Shyam Siddharth Smita Sneha Sonali Sonia Subhash Sudha Sudhir Sujata Suman Sumit Sunanda Sunil Sunita Suraj Surendra Suresh Sushil Sushma Swapnil Swati
        Tanvi Tarun Tejas Umesh Urmila Usha Uttam Vaibhav Vandana Varsha Varun Vasant Vibha Vidya Vijay Vijaya Vikas Vikram Vimal Vinay Vineet Vinod Vipin Vipul Virendra Vishal Vishnu Vivek Yash Yashwant Yogesh Yusuf Zakir
        शर्मा गुप्ता वर्मा सिंह कुमार कुमारी यादव मिश्रा मिश्र तिवारी पांडे पाण्डेय जोशी पटेल शाह जैन अग्रवाल मेहता चौधरी चौहान राठौर सक्सेना श्रीवास्तव त्रिपाठी द्विवेदी चतुर्वेदी दुबे शुक्ला ठाकुर राजपूत सोनी माथुर भट्ट देसाई पाटिल कुलकर्णी देशमुख नायर रेड्डी राव खान अंसारी बंसल गोयल गर्ग मित्तल सिन्हा प्रसाद देवी
        राजेश सुरेश रमेश महेश दिनेश मुकेश राकेश संजय अजय विजय अनिल सुनील अशोक विनोद प्रमोद मनोज अमित रोहित राहुल विकास दीपक संतोष सीता गीता सुनीता अनीता कविता रेखा सविता मीना पूजा नेहा प्रिया विक्रम रवि मोहन
        """);

    // Capitalised words that stand next to names without being part of them.
    private static readonly HashSet<string> NotName = Words("""
        The This That These Those And Or For From With Without Under Upon Between Before After Against Into Over By To Of In On At As Is Are Was Were Has Have Had Will Shall May Not No Yes If When Where Which Who Whose All Any Each Every Both
        Dear Sir Madam Mr Mrs Ms Dr Shri Sri Smt Sh Kumari Messrs Hon Honble Justice Respected Regards Sincerely Thanking Yours Kind Attention Attn Subject Ref Reference Name Date Place Page Sheet Section Sub Clause Rule Act Order Notice Letter Annexure Schedule Form Table Total Amount Balance Opening Closing Invoice Bill Receipt Payment Paid Received Credit Debit Cash Bank Cheque Account Ledger Voucher Journal Tax Income Gst Pan Tan Demand Interest Penalty Fee Assessment Year Financial Return Audit Report Statement Deed Agreement Party Buyer Seller Vendor Customer Supplier Client Director Partner Proprietor Manager Officer Commissioner Assessee Appellant Respondent Applicant Petitioner Trustee Member Secretary Chairman President Treasurer Witness Signature Signed Authorised Authorized Representative Son Daughter Wife Husband Father Mother
        January February March April May June July August September October November December Monday Tuesday Wednesday Thursday Friday Saturday Sunday Jan Feb Mar Apr Jun Jul Aug Sep Sept Oct Nov Dec
        India Indian Government State Central National Ministry Department Court High Supreme Tribunal University College School Hospital Scheme Yojana
        """);

    private static readonly HashSet<string> FirmWords = Words("""
        Pvt Private Ltd Limited LLP Inc Co Company Corp Corporation Traders Trading Enterprise Enterprises Industries Industry Associates Agency Agencies Brothers Bros Sons Stores Store Steel Steels Textiles Logistics Packaging Services Service Solutions Technologies Tech Consultants Consultancy Constructions Construction Builders Developers Engineering Engineers Exports Imports Pharma Chemicals Foods Motors Electricals Electronics Hardware Jewellers Jewelers Properties Infra Infrastructure Finance Capital Holdings Group Trust Society Foundation Bank Transport Travels Mills Metals Plastics Papers Printers Telecom Power Energy Lubricants Retail Mart Hotel Hotels
        """);

    // Ordinary words that official papers and business letters like to write with a capital.
    private static readonly HashSet<string> Ordinary = Words("""
        About Above Accordance Accordingly Active Actual Additional Address Advance After Again Aggregate Air All Also Although Among An Annual Another Appeal Apply Area Article Artificial Asset Assets Associated Authority Average Basic Basis Because Below Best Block Board Body Bond Book Books Box Branch Brief Brought Building Bulk Business But By Call Can Capital Car Card Carried Case Category Centre Chapter Charge Charged Charges Chartered Chief Child City Civil Class Closed Code Cold Colony Commercial Common Compact Computer Consolidated Contract Copy Corporate Cost Could Council Country Cross Current Custom Customs Daily Data Day Days Dealer Dealers Declared Deemed Default Deferred Delivery Depreciation Deputy Description Desktop Detail Details Digital Direct Disclosure District Dividend Do Does Document Documents Domestic Double Draft Due Duty During Early East Eastern Electronic Eight Email Employee Employer End Equal Equity Error Estate Even Event Evidence Except Excess Exchange Exempt Existing Expense Expenses Export Express External Extra Fact Factory Family Farm Federal Field File Files Final Fire First Fiscal Five Fixed Flat Floor Follow Food Foreign Four Free Freight Fresh Friend Full Fund Funds Further Future Gain Gains General Gift Global Go Gold Good Goods Great Green Grid Gross Ground Growth Guide Half Hand Hard Head Health Hearing Heavy Here High Hindu Hindi English Home House How However Human Identity Import Important In Index Individual Industrial Inspector Insurance Internal International Inventory Investment Issue Issued Item Items Job Joint Joint Key Labour Lakh Lakhs Crore Crores Land Language Large Last Late Later Law Lead Leave Left Legal Less Let Level Liability Licence License Life Light Line List Loan Local Long Loss Low Machine Machinery Main Major Make Management Manual Map Marginal Mark Market Material Matter Maximum Medical Memorandum Mercantile Method Middle Minimum Minor Mobile Model Money Month Monthly More Most Motor Multi Municipal Must Mutual My Near Net New Next Nil Nine Non None Normal North Northern Note Notes Now Number Object Of Off Official Often Old Once One Online Only Open Operating Optional Original Other Our Out Output Outstanding Overall Own Owner Paper Paragraph Parcel Parent Part Particulars Partial Parties Passport Past People Per Percent Period Permanent Personal Phone Place Plan Plant Please Plot Point Police Policy Post Power Present Previous Price Primary Prior Private Pro Process Product Products Profit Profits Project Proof Proper Property Provident Provisional Public Purchase Purchases Quarter Quarterly Quick Rate Rates Raw Reader Real Reason Record Records Recovery Red Refund Registered Regional Regular Related Relevant Rent Repair Repairs Request Required Residential Resident Result Results Reverse Revenue Review Right Rights Risk Road Room Round Rule Rules Rural Safe Salary Sale Sales Same Savings Scan Season Second Secured Securities Security See Self Senior Series Set Seven Several Share Shares She Ship Shipping Shop Short Show Side Simple Since Single Site Six Slab Slump Small Smart So Social Software Sole Solar Some South Southern Space Special Specified Spot Staff Stage Stamp Standard Start Status Stay Step Still Stock Stop Street Strict Studio Such Sum Summary Super Supplementary Supply Support Surcharge System Take Taxable Team Tele Ten Term Terms Test Text Than Their Then There Therefore Third Three Through Time Title Today Together Tool Tools Top Town Track Trade Traffic Transfer Trial Trust Turnover Twelve Two Type Unit Units Until Up Upper Urban Urgent Use Used User Valid Value Various Vehicle Version Very View Visual Wage Wages Waiver Ward Water Way We Wealth Web Weekly West Western What While White Whole Why Wide Window Windows Within Word Words Work Works Works World Write Written Yearly Yesterday Yet You Your Zero Zone
        Background Block Button Click Cloud Command Copyright Default Download Drag Drop Embedded Feature Features Firewall Guard Guides Installer Interactive Layer Offline Package Panel Privacy Reorder Setup Source Tab Tabs Token Tokens Undo Virtual Warm Workspace Contributor Contributors Derivative Exhibit Grant Licensee Licensor Patent Warranty Warranties
        Accountant Advocate Agent Architect Auditor Banker Broker Cashier Clerk Collector Consultant Contractor Customer Doctor Driver Engineer Judge Landlord Lawyer Magistrate Notary Nurse Registrar Tenant Teacher
        Delhi Mumbai Kolkata Chennai Bengaluru Bangalore Hyderabad Pune Ahmedabad Surat Jaipur Jodhpur Udaipur Kota Ajmer Lucknow Kanpur Nagpur Indore Bhopal Patna Noida Gurgaon Gurugram Faridabad Ghaziabad Chandigarh Ludhiana Amritsar Agra Varanasi Nashik Thane Vadodara Rajkot Coimbatore Madurai Kochi Mysore Mysuru Guwahati Ranchi Raipur Dehradun Shimla Goa Gujarat Rajasthan Maharashtra Karnataka Kerala Punjab Haryana Bihar Assam Odisha Telangana Tamil Nadu Bengal Pradesh Uttar Madhya Andhra Himachal Jharkhand Chhattisgarh Uttarakhand Asia Europe America United States Kingdom Washington American British London York Singapore Dubai
        Microsoft Google Claude Excel Adobe Acrobat Apple Android Tally Oracle Linux Chrome Office Markdown Python Reserve Lok Rajya Sabha
        """);

    [GeneratedRegex(@"(?i)(?:ing|tion|tions|sion|sions|ment|ments|ness|ity|ities|ance|ences?|able|ible|ical|ally|ated|ised|ized|ship|ology|graph|ware|less|ful|ive|ous|wise|ward|ary|ory)$")]
    private static partial Regex OrdinaryEndingRegex();

    // A word is letters plus vowel signs, so Hindi words stay whole.
    [GeneratedRegex(@"\p{L}[\p{L}\p{M}]*(?:['’]\p{L}+)?")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"(?<![\p{L}\p{M}])(?:(?:Mr|Mrs|Ms|Dr|Shri|Sri|Smt|Sh|Km|Kumari|Prof|Adv|CA)\b\.?|(?:[SDWC]/[Oo])|(?:Name|Assessee|Applicant|Appellant|Client|Taxpayer|Noticee|Proprietor|Party)[ \t]*:)[ \t]*:?[ \t]*(?<val>\p{Lu}[\p{L}\p{M}]*\.?(?:[ \t]+\p{Lu}[\p{L}\p{M}]*\.?){0,3})")]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"(?<![\p{L}\p{M}])(?<val>\p{Lu}[\p{L}\p{M}&]*(?:[ \t]+(?:\p{Lu}[\p{L}\p{M}&]*|&)){0,4}[ \t]+(?:(?:Pvt|PVT|Private|PRIVATE)\.?[ \t]+(?:Ltd|LTD|Limited|LIMITED)|LLP|Ltd|LTD|Limited|LIMITED))\b")]
    private static partial Regex FirmRegex();

    public static List<TextPiiMatch> Find(string text)
    {
        var found = new List<TextPiiMatch>();
        if (string.IsNullOrWhiteSpace(text)) return found;
        List<Match> words = [.. WordRegex().Matches(text).Cast<Match>()];

        static bool Upper(Match m) => char.IsUpper(m.Value[0]);
        bool Adjacent(int a, int b) // only spaces, or an initial's full stop, between the two words
        {
            int from = words[a].Index + words[a].Length;
            string gap = text[from..words[b].Index];
            return gap.Length is > 0 and <= 3 && gap.Trim(' ', '\t').Length == (gap.Contains('.') ? 1 : 0)
                && (!gap.Contains('.') || words[a].Length <= 2);
        }

        for (int i = 0; i < words.Count; i++)
        {
            Match w = words[i];
            if (!Known.Contains(w.Value) || InsidePlaceholder(text, w.Index)) continue;
            // In a line written in capitals every neighbour looks like a name, so there only known names and initials join.
            bool shouting = w.Length > 1 && w.Value.All(c => !char.IsLower(c)) && char.IsUpper(w.Value[0]);
            bool Joins(int k) => Known.Contains(words[k].Value)
                || (Upper(w) && Upper(words[k]) && !NotName.Contains(words[k].Value) && (!shouting || words[k].Length == 1 || FirmWords.Contains(words[k].Value)));

            int first = i, last = i;
            while (first > 0 && i - first < 2 && Adjacent(first - 1, first) && Joins(first - 1)) first--;
            while (last + 1 < words.Count && last - i < 3 && Adjacent(last, last + 1) && Joins(last + 1)) last++;
            Add(words[first].Index, words[last].Index + words[last].Length);
            i = last;
        }

        AddUnknownNames();
        foreach (Match m in TitleRegex().Matches(text))
        {
            // Stop at the first word that belongs to the sentence ("Mr Zubin Under Secretary").
            Group g = m.Groups["val"];
            int end = g.Index;
            foreach (Match w in WordRegex().Matches(g.Value))
            {
                if (NotName.Contains(w.Value)) break;
                end = g.Index + w.Index + w.Length;
            }
            if (end - g.Index >= 2) Add(g.Index, end);
        }
        foreach (Match m in FirmRegex().Matches(text))
        {
            Group g = m.Groups["val"];
            int start = g.Index;
            foreach (Match w in WordRegex().Matches(g.Value))
            {
                if (!NotName.Contains(w.Value) && !Ordinary.Contains(w.Value)) { start = g.Index + w.Index; break; }
            }
            if (WordRegex().Matches(text[start..(g.Index + g.Length)]).Any(w => !FirmWords.Contains(w.Value))) Add(start, g.Index + g.Length);
        }
        return found;

        // Two to four capitalised words in a row inside a sentence, none of them an ordinary word: a name the list does not know.
        // Headings (no small word on the line) are left alone, because there every word has a capital.
        void AddUnknownNames()
        {
            HashSet<string> small = new(words.Where(w => !Upper(w)).Select(w => w.Value), StringComparer.OrdinalIgnoreCase);
            bool NameLike(Match w) => Upper(w) && w.Length > 1 && w.Value.Skip(1).Any(char.IsLower) && w.Value.Skip(1).All(c => !char.IsUpper(c))
                && !NotName.Contains(w.Value) && !FirmWords.Contains(w.Value) && !Ordinary.Contains(w.Value) && !small.Contains(w.Value) && !OrdinaryEndingRegex().IsMatch(w.Value)
                && !InsidePlaceholder(text, w.Index);
            for (int i = 0; i < words.Count; i++)
            {
                if (!NameLike(words[i])) continue;
                int last = i;
                while (last + 1 < words.Count && Adjacent(last, last + 1) && (NameLike(words[last + 1]) || (words[last + 1].Length == 1 && Upper(words[last + 1])))) last++;
                int count = last - i + 1, start = words[i].Index, end = words[last].Index + words[last].Length;
                if (count is >= 2 and <= 4)
                {
                    int lineStart = text.LastIndexOf('\n', start) + 1, lineEnd = text.IndexOf('\n', end);
                    string line = text[lineStart..(lineEnd < 0 ? text.Length : lineEnd)];
                    if (WordRegex().Matches(line).Any(w => !Upper(w))) Add(start, end);
                }
                i = last;
            }
        }

        void Add(int start, int end) => found.Add(new TextPiiMatch("Name", text[start..end], start, end - start));
    }

    /// <summary>A labelled name can run on into the sentence after it; keep only the part before the first ordinary word.</summary>
    public static TextPiiMatch TrimToName(TextPiiMatch m)
    {
        if (m.Category != "Name") return m;
        int end = 0, count = 0;
        foreach (Match w in WordRegex().Matches(m.MatchedText))
        {
            if (count > 0 && (char.IsLower(w.Value[0]) || NotName.Contains(w.Value) || Ordinary.Contains(w.Value))) break;
            end = w.Index + w.Length;
            count++;
        }
        return count >= 2 && end < m.MatchedText.Length ? m with { MatchedText = m.MatchedText[..end], Length = end } : m;
    }

    /// <summary>
    /// Words of an already recognised person that identify the person alone: "Sharma" of "Vikram Sharma". Skipped for firms
    /// and for words the document also uses in lower case, because those are ordinary words.
    /// </summary>
    public static List<string> PartsOf(string fullName, Func<string, bool> usedInLowerCase)
    {
        List<string> words = [.. WordRegex().Matches(fullName).Select(m => m.Value)];
        if (words.Count is < 2 or > 5 || words.Any(FirmWords.Contains)) return [];
        return [.. words.Where(w => w.Length >= 4 && !NotName.Contains(w) && !usedInLowerCase(w.ToLowerInvariant())).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool InsidePlaceholder(string text, int index) => index > 0 && text[index - 1] == '[' && Regex.IsMatch(text.AsSpan(index), @"^[A-Z][A-Z0-9_]*_\d+\]");
}
